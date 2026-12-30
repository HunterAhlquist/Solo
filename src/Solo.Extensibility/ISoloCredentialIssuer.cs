namespace Solo.Extensibility;

/// <summary>
/// Revokes extension-issued user credentials when a super admin signs a user out everywhere (contract 1.7).
/// Register with <see cref="ExtensionServiceCollectionExtensions.AddCredentialIssuer{TIssuer}"/>.
/// </summary>
public interface ISoloCredentialIssuer
{
    /// <summary>Revokes all active credentials issued to <paramref name="holder"/> and returns the count revoked.</summary>
    Task<int> RevokeAllAsync(CredentialHolder holder, CancellationToken ct);
}

/// <summary>Identity of the user whose extension credentials are being revoked.</summary>
public sealed record CredentialHolder(Guid UserId, string Issuer, string Subject);
