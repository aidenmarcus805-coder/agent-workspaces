# Desktop design system

[Design.cs](../apps/desktop/Design.cs) owns the native palette, typography, control states, icons and sizing. Use the existing roles when adding a command. The optional [Codex++ adapter](../integrations/codex-plusplus/index.js) mirrors these roles with host CSS variables and inline SVG. It runs inside Codex. The switcher does not start a browser.

## Layout

Use four logical pixels as the spacing unit. Scale geometry once with the form's DPI. Use 18 px for titles, 14 px for labels and body, 12 px for captions and 16 px for symbols at 96 DPI. Give icon commands at least 32 px and keep preview actions in a 44 px strip. Reserve space for both strips before fitting the monitor. Keep the native dock nonactivating so a click does not take keyboard focus from the app in use.

Clicking a dock row opens the viewer. The arrow leaving a square brings a window to Main. The final button pauses, resumes or returns control. Offline rows omit both commands. The viewer and tray offer text equivalents. Pair status colors with words and reserve the red frame for direct control.

## Rendering

* DWM supplies the actual Mica backdrop. Respect the Windows app theme, transparency preference, accent and high contrast. Fall back to an opaque surface. Do not blur a desktop capture or paint highlights. Only use an unfiltered wallpaper image to fill a missing desktop thumbnail.
* Direct2D and DirectWrite draw the buttons, labels and Segoe Fluent Icons. Use Segoe MDL2 Assets on systems without Fluent. Keep the native drawing DLL and executable together. GDI+ remains available for image work and fallback.
* Windows.UI.Composition owns the moving tab and dock selection marks on the existing UI thread. Retarget the spring on a selection change. Use a static mark when motion is disabled or composition fails. The viewer still coordinates image and thumbnail bounds on its animation tick. Stop that tick at rest.
* Keep the Codex++ surfaces opaque. Use host colors and reduced-motion and forced-color media queries. Treat monitor images as content and keep the preview aspect ratio.

## Verification

After npm run build, run tests/desktop.ps1 on an interactive Windows desktop with a current SDK. Set AW_THEME_PREVIEW to an existing directory to save dock and viewer control renders. These are synthetic workspace fixtures. Offscreen bitmaps do not contain compositor visuals or live DWM thumbnails. The tests exercise the compositor separately. Open tests/adapter.html for sample settings or append #live for a sample live view. Both use in-memory data only.
