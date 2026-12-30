# Themes

The reference for theme packages is the documentation site, published at
<https://hunterahlquist.github.io/Solo/themes/> and written in this repository:

| For | Read |
| --- | --- |
| What a theme controls, a first theme, the package layout and its limits, contrast | [site/themes/index.md](../site/themes/index.md) |
| Every field of `theme.json` | [site/themes/reference.md](../site/themes/reference.md) |
| Packing fonts, and the stylesheet | [site/themes/fonts-and-css.md](../site/themes/fonts-and-css.md) |
| Installing and removing a package, and the directory's permissions | [site/admin/packages.md](../site/admin/packages.md#install-a-theme) |

A change to what a theme can do is documented there, once. What is left here is
what only someone changing the theme system needs, which the site leaves out.

- **The built-in themes** under `src/Solo.Api/Themes/` are packages, unzipped.
  The site's stylesheet (`site/assets/css/docs.css`) copies the default one's
  palette, font and sizes, so those two change together.
- **Two settings, deliberately kept apart.** Which theme is the instance's
  branding: site-wide, chosen by the super admin, stored in the database. Light
  or dark is each person's, stored in that browser's `localStorage`; "Match
  system" follows `prefers-color-scheme` and keeps following it.
- **There is no upload button, on purpose.** A theme's stylesheet can restyle
  anything on the page, so installing one stays at the same trust level as
  deploying the app.
- **Why the manifest is strict.** File and folder names are letters, digits,
  `.`, `_` and `-` because they end up in URLs and in generated CSS, and this
  way neither needs escaping. A colour that is not a hex value, a colour
  function or a keyword is refused because palette values are emitted as CSS
  custom-property values, where a stray `}` would break the block. Quotes
  around a font family name are stripped on import: MudBlazor adds its own, and
  `''Segoe UI''` silently takes the whole `font-family` declaration down.
- **Contrast is tested.** `ThemeContrastTests` asserts WCAG AA across every
  built-in theme in both schemes: 4.5:1 for text on the three surfaces, 3:1 for
  accents and app-bar text, 4.5:1 for labels on filled controls. A new built-in
  theme is covered without being listed.
- **The desktop app's sign-in page** (`/desktop-auth`, served by the API rather
  than the client) wears the login background and logo, plus the palette, fonts
  and corner radius. It picks the palette from the system's
  `prefers-color-scheme`, since the app's own scheme choice is stored on another
  origin, and it does not load the theme's stylesheet, whose selectors target
  the client's components.
- **The app background is never drawn at full strength.** The web client draws
  it at half (`--solo-backdrop-strength`), the native app at a quarter, fixed,
  since more of its text sits on the bare page. Inside an app that hosts the web
  client the picture is the app's to draw, and the client leaves it out.
- **Content URLs carry a hash of the package** and are served `immutable`, so a
  changed file has a new URL and nothing needs a version in its name.
- **A package that fails to load** leaves the previous set serving until a scan
  succeeds, so a half-copied zip can't take the site down; a themes directory
  the non-root container user (UID `1654`) cannot read leaves the built-in
  themes only, named in Admin settings and in the startup log.
