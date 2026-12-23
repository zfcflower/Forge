# Third-party notices

`Forge.App` carries icon geometry adapted from the projects below and embeds it as path data. Each section names what was
taken, where it lives, and the license and copyright line the upstream project requires.

Release artifacts must ship this file: the license below requires its notice and permission text to travel with the
binaries, so the published output of `Forge.App` (the app package, the installer payload and any tool package) carries
`THIRD_PARTY_NOTICES.md` next to the assembly that contains the adapted geometry.

## Fluent System Icons — adapted icon geometry

- Project: Fluent System Icons, <https://github.com/microsoft/fluentui-system-icons>
- License: MIT, Copyright (c) 2020 Microsoft Corporation (license text below)
- Taken from: the 24 px icon set published as `@fluentui/svg-icons` `1.1.345` (npm, matching `main` of the repository
  above). Only the `d` attribute of each icon's `<path>` is copied; the SVG wrapper, the `fill` colour, the `viewBox` and
  any `stroke-*` attributes are dropped.
- What was adapted, in `src/Forge.App/Resources/Icons.axaml` (one `StreamGeometry` per icon, on Fluent's 24×24 grid):
  `add`, `alert`, `arrow_autofit_width`, `arrow_clockwise`,
  `arrow_collapse_all`, `arrow_download`, `arrow_maximize_vertical`, `arrow_minimize_vertical`, `arrow_undo`, `bot`, `branch`, `branch_compare`, `arrow_up`, `arrow_upload`, `book`,
  `chat_sparkle` (regular + filled), `checkmark`, `checkmark_circle`, `chevron_down`, `chevron_left`, `chevron_right`, `chevron_up`,
  `circle`,
  `circle_half_fill`, `cloud_arrow_down`, `code_block`, `color`, `comment_add`, `copy`, `delete`, `desktop_toolbox`, `dismiss`, `document_bullet_list_clock`,
  `edit`, `edit_arrow_back`, `eye`, `flash` (regular + filled), `folder`,
  `folder_add`, `home_garage`, `layer`, `more_horizontal` (regular + filled), `pause_circle`, `person`, `pin` (regular +
  filled), `plug_connected`, `local_language`, `save`, `search`, `send`, `server`, `settings`, `shield_checkmark`, `sparkle`, `square`,
  `square_multiple`, `star` (regular + filled), `stop`, `subtract`, `text_wrap`, `window_new_rotate_180`, `wrench`,
  `code`, `document_text`, `globe`, `info`, `lightbulb`, `task_list_ltr`, `warning`;
  the model-capability icons (2026-11) add `brain_sparkle`, `document_pdf`, `image`, `speaker_2`, `text_description` and `video`.
  The waiting state of a tool call (2026-11-26) adds `clock`.
  The picture viewer (2026-11) adds `zoom_in`, `zoom_out`, `scale_fit` and `full_screen_maximize`.
  The tool timeline's per-kind icons add `edit_arrow_back`, `tray_item_remove` (both variants), plus the filled
  variants of `copy` and `delete`; `folder_list` exists only at 20 px, so both of its variants are scaled by
  24/20 into the 24 grid the app renders on (the same treatment `panel_bottom` gets).
  The chat timeline (wave W13) added a second, exact regular variant of `search`, `edit`, `globe`, `plug_connected`,
  `shield_checkmark` and `wrench` (`*Regular` + `*Filled` in `Icons.axaml`) because the older outline keys were
  coordinate-rounded replays of the same FIS path; the two variants of one node type must be the same glyph at two weights.
  The composer's attach and history buttons (2026-11) add `attach`, `chat_history`, `comment_note` and `arrow_up_right`;
  the set has no `location_arrow_up`, so "locate the message" wears `arrow_up_right` — the closest published glyph.
  `comment_note` is the one icon shipped as two `<path>` elements, so both subpaths are concatenated into one geometry.
- One icon comes from the 20 px set: `panel_bottom` exists only at 20 px, so its path was scaled by 24/20 about the grid
  centre into the 24 grid the app renders on (`IconTerminal`, the terminal button).
- The same geometry, for the tree glyphs, is reused through `src/Forge.App/ViewModels/TreeIcons.cs` (`branch`,
  `branch_fork`, `code`, `cube`, `document`, `folder_open`, `history`, `text_bullet_list` on top of the icons above).
- Nothing in the app's iconography is drawn locally: every glyph is copied from the set, and the one 20 px exception is
  only scaled, never redrawn.

### License text

```
MIT License

Copyright (c) 2020 Microsoft Corporation

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## OpenCode — done notification sound

- Project: OpenCode, <https://github.com/anomalyco/opencode>
- License: MIT, Copyright (c) 2025 opencode (license text below)
- Taken from: `packages/ui/src/assets/audio/bip-bop-01.mp3` in the OpenCode repository (`dev` branch; the same asset is
  embedded in OpenCode 2.6.3 and mapped there to the semantic `done` sound). It is decoded to 16-bit PCM WAV and
  attenuated to OpenCode's default attention volume (0.4); the bytes ship as `src/Forge.App/Assets/notification-done.wav`
  and are played unchanged by `src/Forge.App/Notifications/NotificationSound.cs`.
- Release artifacts must carry this notice next to the binary that plays the sound.

### License text

```
MIT License

Copyright (c) 2025 opencode

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
