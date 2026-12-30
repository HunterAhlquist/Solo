# ---------------------------------------------------------------------------
# Build stage: restore is layered separately so dependency downloads cache
# across builds. Solo.Api references Solo.Client, so publishing the API also
# publishes the Blazor WASM client into its wwwroot — deployment stays a single
# container.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Solo.Shared and Solo.Extensibility import their package metadata from here,
# so restore can't evaluate either project without it. Nor can it resolve any
# package without the versions, which no project carries itself.
COPY build/contract-package.props build/
COPY Directory.Packages.props ./
COPY src/Solo.Shared/Solo.Shared.csproj src/Solo.Shared/
COPY src/Solo.Data/Solo.Data.csproj src/Solo.Data/
COPY src/Solo.Extensibility/Solo.Extensibility.csproj src/Solo.Extensibility/
COPY src/Solo.Extensions/Solo.Extensions.csproj src/Solo.Extensions/
COPY src/Solo.Client/Solo.Client.csproj src/Solo.Client/
COPY src/Solo.Api/Solo.Api.csproj src/Solo.Api/
RUN dotnet restore src/Solo.Api/Solo.Api.csproj

COPY src/ src/

# The release version and commit, from CI (.github/workflows/ci.yml). Without
# them the server reports the SDK's 1.0.0 and nobody can tell which image is
# running. Declared after restore so a new version doesn't redo the restore.
ARG SOLO_VERSION=
ARG SOLO_REVISION=
RUN dotnet publish src/Solo.Api/Solo.Api.csproj -c Release -o /app /p:UseAppHost=false \
    "/p:SoloServerVersion=${SOLO_VERSION}" "/p:SoloSourceRevision=${SOLO_REVISION}"

# ---------------------------------------------------------------------------
# Runtime stage: non-root, listens on 8080.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .

# Themes volume mount point (Themes__Directory). Created here, owned by the user
# the app runs as, because Docker seeds a *named* volume from the image — so the
# volume inherits this ownership and the non-root app can read it. A volume
# mounted over a path that doesn't exist in the image is created root-owned
# instead, which the app cannot list at all.
#
# This does nothing for a HOST PATH mount (`/mnt/tank/...:/data/themes`), where
# the host's own ownership wins: make that path readable by UID $APP_UID
# yourself. Either way the app degrades to built-in themes and reports the
# problem in Admin settings rather than failing.
# Extensions volume (Extensions__Directory) sits beside it, created the same
# way and for the same reason. Unlike themes there is no rescan: controllers and
# DI are fixed once the host is built, so installing or updating an extension
# takes a container restart.
# So is the files folder (Files__Directory), except that nothing is stored there
# until the setting names it: unmounted, it goes with the container.
RUN mkdir -p /data/themes /data/extensions /data/files && chown -R $APP_UID:$APP_UID /data

EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Solo.Api.dll"]
