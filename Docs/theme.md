# Device Advisor theme

A portable description of the look and feel used by Device Advisor, written so the same
visual system can be applied to another app (WPF or otherwise) without reading this
code base. The source of truth in this repo is `DeviceAdvisor/Styles/Theme.xaml`
(tokens and control styles), `DeviceAdvisor/Controls/Converters.cs` (status colours) and
`DeviceAdvisor/Services/PdfReportService.cs` (the print variant).

The style is a Fluent / Intune admin-center look: a near-black top bar, a white left
navigation rail, a warm light-grey page with white bordered cards, one blue accent, and
status always expressed the same way everywhere (a small dot, a tinted pill, and
darkened text in the same hue). Light by default, with a near-black dark mode (3.6) one
click away in the top bar. No gradients, no heavy shadows, no
decorative colour.

---

## 1. Principles

1. **One accent.** Blue `#0078D4` is the only brand colour. It marks the selected item,
   the primary action, links, icons in tiles and the focus ring. Nothing else is blue.
2. **Neutrals are warm greys**, not pure greys (`#F7F7F7`, `#E1DFDD`, `#605E5C`,
   `#201F1E`). They come from the Fluent neutral ramp.
3. **Status is semantic and triple-coded.** Good / Warning / Critical / Info each have a
   *fill* (dot), a *text* (darkened, readable on white) and a *soft* (pill background)
   value. Never show status by colour alone: there is always a dot plus a word.
4. **Cards on a grey page.** Content lives in white cards with a 1px hairline border and
   a 6px radius. Cards do not cast shadows. Shadows are reserved for things that float
   over the page (blade, drawer, busy dialog).
5. **Quiet chrome.** Buttons in the command bar are transparent until hovered. Only the
   one primary action per surface is filled blue.
6. **Dense but legible.** Base text is 14px, data text is 13px, metadata is 12px, labels
   and eyebrows are 11px semibold. Row height in tables is 34px.
7. **Motion is functional.** The only animations are the blade sliding in (220 ms) and the
   indeterminate progress bar. Hover states are instant.

---

## 2. Fonts

| Token | Stack | Use |
| --- | --- | --- |
| `AppFont` | `Segoe UI Variable Text, Segoe UI, Arial` | Everything by default. Set on the Window. |
| `DisplayFont` | `Segoe UI Variable Display, Segoe UI, Arial` | Page titles, blade titles, KPI numbers, summary headlines (sizes 17 and up). |
| `IconFont` | `Segoe Fluent Icons, Segoe MDL2 Assets` | All glyphs. No bitmap icons anywhere. |
| Mono | `Consolas` | Text file previews in the blade only. |
| PDF | `Segoe UI` | The printed report. |

Weights: Regular and SemiBold only. Bold is never used. Italic is used once, for card
footnotes.

Window-level rendering settings that make the text look right:

```xml
UseLayoutRounding="True"
SnapsToDevicePixels="True"
TextOptions.TextFormattingMode="Display"
TextOptions.TextRenderingMode="ClearType"
FontFamily="{StaticResource AppFont}" FontSize="14"
Foreground="{StaticResource InkBrush}" Background="{StaticResource PageBrush}"
```

---

## 3. Palette

### 3.1 Core tokens

| Token | Hex | Use |
| --- | --- | --- |
| `AccentBrush` | `#0078D4` | Primary buttons, links, selected-nav indicator and icon, focus border, icon tiles, active chips |
| `AccentDarkBrush` | `#005A9E` | Primary button hover, link hover, selected tab text, busy-strip text |
| `AccentDeepBrush` | `#004578` | Primary button pressed |
| `AccentLightBrush` | `#EFF6FC` | Icon tile background, selected table row, keyboard-focused group header, busy strip, Info soft |
| `TopBarBrush` | `#1B1A19` | Top bar background |
| `TopBarHoverBrush` | `#323130` | Top bar button hover, admin pill background, active activity toggle |
| `PageBrush` | `#F7F7F7` | Window / page background, column headers, dialog and blade footers, status bar, choice boxes, chips |
| `CardBrush` | `#FFFFFF` | Cards, nav rail, page header, blade, drawers, grids |
| `NavBrush` | `#FFFFFF` | Navigation rail (same as card, separate token so it can diverge) |
| `LineBrush` | `#E1DFDD` | Hairline borders on cards, grids, rails, footers; disabled primary button |
| `LineSoftBrush` | `#EDEBE9` | Row dividers inside lists and tables, progress track |
| `HoverBrush` | `#F3F2F1` | Hover background for quiet buttons, nav items, rows, column headers |
| `PressedBrush` | `#EDEBE9` | Pressed background for quiet buttons |
| `SelectedBrush` | `#EDEBE9` | Selected nav item background |
| `InkBrush` | `#201F1E` | Primary text |
| `MutedBrush` | `#605E5C` | Secondary text, labels, column headers, descriptions, icon buttons |
| `FaintBrush` | `#8A8886` | Tertiary text, placeholders, nav group headers, eyebrows in blade, secondary button border, neutral dot |

### 3.2 Status tokens

Three values per status. *Fill* is the 8px dot. *Text* is the colour of the word next to
it (dark enough to read on white). *Soft* is the pill or banner background behind the
text colour.

| Status | Fill (dot) | Text | Soft (background) | Meaning |
| --- | --- | --- | --- | --- |
| Good | `#107C10` | `#0B6A0B` | `#DFF6DD` | Healthy, passed, enabled, done |
| Warning | `#D9A300` | `#835C00` | `#FFF4CE` | Needs attention, not urgent |
| Critical | `#D13438` | `#A4262C` | `#FDE7E9` | Failed, missing protection, destructive action |
| Info | `#0078D4` | `#005A9E` | `#EFF6FC` | Neutral note, in progress |
| None | `#8A8886` | `#201F1E` | `#F3F2F1` | No status; dot is hidden |

Named brushes exposed in XAML for the common cases: `GoodBrush`, `GoodSoftBrush`,
`WarningTextBrush`, `WarningSoftBrush`, `CriticalBrush`, `CriticalTextBrush`,
`CriticalSoftBrush`. Everything else goes through the `StatusToBrushConverter` with
parameter `fill` (default), `text` or `soft`.

Banner borders (status / info bar under the page header): Good uses `#9FD89F`, Critical
uses `#F1A6AA` on top of the soft background.

### 3.3 Top bar accents

The top bar is the only dark surface, so it has its own small set of text colours.

| Hex | Use |
| --- | --- |
| `#FFFFFF` | App title, computer name, icons |
| `#C8C6C4` | Tagline, user name, admin pill icon |
| `#A19F9D` | Timestamp |
| `#F3F2F1` | Admin pill text |
| `#4A4846` | 1x18 vertical divider |
| `#4A3F00` / `#8A6D00` / `#6B5A00` | "Standard user" pill: background / border / hover |
| `#FFD766` / `#FFE8A3` | "Standard user" pill: icon / text |

### 3.4 Band colours

Used as 3px left stripes to group related rows (duplicate-file groups). Six muted hues
cycle so neighbours read as different blocks without turning the table into a rainbow.

`#0078D4` `#8764B8` `#038387` `#CA5010` `#498205` `#C239B3`

### 3.5 Overlays and misc

| Hex | Use |
| --- | --- |
| `#33000000` | Backdrop behind the blade |
| `#22000000` | Backdrop behind the settings drawer |
| `#D9F7F7F7` | Full-page busy overlay (page colour at 85%) |
| `#FBFDFF` | Tile hover background |
| `#D8ECFB` | Count text on an active (blue) filter chip |


### 3.6 Dark mode

A "dark dark" theme: a near-black page, cards one step up, a pure black top bar. Same
tokens, same structure, same single accent. Light values are unchanged from 3.1 to 3.5.

How it works in WPF: the palette is its own dictionary (`Styles/Light.xaml`,
`Styles/Dark.xaml`) merged first in `App.xaml`, every brush is referenced with
`{DynamicResource ...}`, and `ThemeService` swaps that one dictionary. The window
recolours live, title bar included (DWM immersive dark mode). Status colours come from a
converter, so the switch re-runs just those bindings. The choice is saved in `apps.json` (`"ui": {"theme"}`);
`--theme light|dark` overrides it for one run. Both palettes must hold the same keys;
the self-test checks that and the contrast floors.

In dark mode the accent splits: a lighter blue for anything drawn *on* the page (links,
glyphs, focus, selected-nav bar) and a deeper blue for fills behind white text. Hence
the `AccentFill*` tokens, which equal the accent in light mode.

| Token | Light | Dark | Note |
| --- | --- | --- | --- |
| `AccentBrush` | `#0078D4` | `#479EF5` | Foreground accent |
| `AccentDarkBrush` | `#005A9E` | `#7FBCF7` | "Stronger" accent text: lighter in dark |
| `AccentLightBrush` | `#EFF6FC` | `#0E2235` | Tile, selected row, busy strip |
| `AccentFillBrush` | `#0078D4` | `#0F6CBD` | Primary button, active chip, badges, checked box |
| `AccentFillHoverBrush` | `#005A9E` | `#1572C9` | |
| `AccentFillPressedBrush` | `#004578` | `#0B5394` | |
| `TopBarBrush` / hover | `#1B1A19` / `#323130` | `#000000` / `#262626` | |
| `PageBrush` | `#F7F7F7` | `#0A0A0A` | |
| `CardBrush` | `#FFFFFF` | `#151515` | Also blade, drawer, header, grids, dialogs |
| `NavBrush` | `#FFFFFF` | `#111111` | |
| `ControlBrush` | `#FFFFFF` | `#1C1C1C` | Inputs, secondary and blade buttons |
| `LineBrush` / `LineSoftBrush` | `#E1DFDD` / `#EDEBE9` | `#2B2B2B` / `#212121` | |
| `ControlBorderBrush` / hover | `#8A8886` / `#605E5C` | `#4A4A4A` / `#6E6E6E` | Button and input borders |
| `HoverBrush` / `PressedBrush` / `SelectedBrush` | `#F3F2F1` / `#EDEBE9` / `#EDEBE9` | `#232323` / `#2C2C2C` / `#262626` | |
| `TileHoverBrush` | `#FBFDFF` | `#151C25` | |
| `InkBrush` / `MutedBrush` / `FaintBrush` | `#201F1E` / `#605E5C` / `#8A8886` | `#F0EFEE` / `#A8A6A4` / `#7D7B79` | |
| Good fill / text / soft / border | `#107C10` `#0B6A0B` `#DFF6DD` `#9FD89F` | `#54B054` `#6CCB5F` `#0F2A10` `#1F5A23` | |
| Warning fill / text / soft | `#D9A300` `#835C00` `#FFF4CE` | `#F2C230` `#F5CF5A` `#2E2408` | |
| Critical fill / text / soft / border | `#D13438` `#A4262C` `#FDE7E9` `#F1A6AA` | `#F1707B` `#FF99A4` `#3B1418` `#74303A` | |
| Info fill / text / soft | `#0078D4` `#005A9E` `#EFF6FC` | `#479EF5` `#7FBCF7` `#0E2235` | |
| Blade / drawer backdrop | `#33000000` / `#22000000` | `#99000000` / `#80000000` | Black veils need more weight on black |
| Busy veil | `#D9F7F7F7` | `#D90A0A0A` | Page colour at 85% |

Top-bar text colours (3.3), band stripes (3.4) and the print variant (10) do not change.
Dark neutrals are plain greys: warmth does not survive at these luminances.

Contrast in dark mode (WCAG): Ink on card 15.9, Muted 7.5, Faint 4.3, Accent 6.5, white
on AccentFill 5.4, every status text on its soft 7.6 or better. All at or above light.

Stock controls (scroll bars, check boxes, combo boxes, text and password boxes,
tooltips) keep the Windows look in light mode. `Dark.xaml` gives them dark templates:
slim rounded scroll thumbs with no arrows, a 16px rounded check box filled with
`AccentFill` and a white tick, a `ControlBrush` combo field with a card-coloured list,
inputs with a 4px radius and an accent border on focus. It also overrides the
`SystemColors` text and window brushes so unstyled text and focus rectangles turn light.
The text-box right-click menu gets keyed dark styles as it opens (WPF builds it as a
private subclass that implicit styles miss). Message boxes and file pickers are native
Windows dialogs and stay light.

---

## 4. Type scale

| Size | Weight | Font | Where |
| --- | --- | --- | --- |
| 30 | SemiBold | Display | KPI headline number |
| 24 | SemiBold | Display | KPI secondary number (text values such as "Up to date") |
| 22 | SemiBold | Display | Page title |
| 20 | SemiBold | App | Dialog heading |
| 19 | Regular | App | Large app search box input |
| 18 | SemiBold | Display | Blade title, drawer title |
| 17 | SemiBold | Display / App | Summary headline in a card, busy dialog title |
| 16 | SemiBold | App | Card title, section heading, activity panel title |
| 15 | SemiBold | App | Top bar app name, overview tile title |
| 14 | Regular | App | Body default, nav labels, primary / secondary buttons, tab labels |
| 13 | Regular | App | Row labels and values, table cells, command buttons, descriptions, blade buttons |
| 12 | Regular | App | Secondary text, breadcrumb, subtitles, notes, status bar, chip labels (SemiBold) |
| 12 | SemiBold | App | Table column headers (Muted), status pill text |
| 11 | SemiBold | App | Eyebrows in UPPERCASE (Muted), nav group headers (Faint), badge counts, blade section titles (Faint) |
| 10 | SemiBold | App | Topic chips, task status pills |

Icon glyph sizes: 9 (sort arrow), 10 to 11 (chevrons, small pills), 12 (icon button),
13 to 15 (inline with text), 16 (nav rail, top bar), 18 (40px icon tile).

Eyebrow labels (`SECURITY SCORE`, `INSTALLED SOFTWARE`) are literal uppercase, 11px
SemiBold, Muted.

---

## 5. Shape, spacing, depth

### Radius

| px | Use |
| --- | --- |
| 1.5 | Selected-nav indicator bar |
| 2 | Progress bar, band stripe |
| 4 | Buttons, inputs, search box, banners, choice boxes, target chips |
| 6 | Cards, icon tiles, blade group containers, group headers, preview box |
| 9 to 10 | Small pills (badge counts, topic chips, admin pill) |
| 12 | Status pills |
| 14 | Filter chips |
| 16 | 32px avatar circle |

### Borders

- Hairline `1px LineBrush` on cards, grids, rails, drawers and footers.
- `LineSoftBrush` `0,0,0,1` between rows in lists and grids.
- Secondary and blade buttons: `1px #8A8886` (Faint).
- Focused search box: accent border, `1,1,1,2` (thicker bottom edge).
- Selected app tab: `0,0,0,2` accent underline.

### Spacing

| Value | Use |
| --- | --- |
| 28, 20, 28, 16 | Page content margin (left, top, right, bottom) |
| 28, 14, 28, 0 | Page header padding |
| 20, 18 | Card padding |
| 16 | Gap between cards and between KPI tiles |
| 16, 14 | Overview tile padding |
| 24, 18, 16, 14 | Blade header padding |
| 24, 16 | Blade body margin |
| 22, 18 | Drawer body margin |
| 28, 24, 28, 8 | Dialog body margin |
| 28, 14 | Dialog and drawer footer padding |
| 10, 8 | Column header padding |
| 10, 6 | Table cell padding |
| 9 | Vertical gap between label/value rows |
| 8 | Gap between adjacent buttons; margin after an icon before its label |
| 176 / 150 | Label column width in card rows / blade rows |
| 1500 | Maximum content width |

### Shadows

Only three elements have shadows. All are `ShadowDepth 0` except the busy card.

| Element | BlurRadius | ShadowDepth | Opacity |
| --- | --- | --- | --- |
| Blade | 28 | 0 | 0.18 |
| Settings drawer | 24 | 0 | 0.16 |
| Busy dialog card | 24 | 4 | 0.12 |

---

## 6. Layout shell

```
+-------------------------------------------------------------------+  48px  TopBar  #1B1A19
| [=] App name | tagline            time  Activity(2)  Admin  Name (o)|
+----------+--------------------------------------------------------+
| Nav 236  | Page header (white, bottom hairline)                    |
| (48 when |   Breadcrumb 12 Muted                                   |
| collapsed|   [icon tile 40] Title 22 Display  / description 13     |
|          |   Refresh  Export PDF | Open last report    [Search box]|
|          +--------------------------------------------------------+
| white    | Page body  #F7F7F7, margin 28/20, max width 1500        |
| right    |   cards, tiles, tables ...                              |
| hairline |                                   [Blade 620 slides in] |
+----------+--------------------------------------------------------+
| Status bar 26px  #F7F7F7  clock 12 Muted          website link     |
+-------------------------------------------------------------------+
```

- **Window:** 1380 x 880 default, 980 x 620 minimum, centred on screen.
- **Top bar:** 48px tall. Left: 48px hamburger button, app name (15 SemiBold white),
  1x18 divider, tagline (13, `#C8C6C4`). Right: timestamp, Activity toggle with a blue
  count badge, elevation pill, computer and user name stacked right-aligned, 32px blue
  avatar circle with a white person glyph.
- **Navigation rail:** 236px expanded, 48px collapsed (icons only). White with a right
  hairline. Items are 40px tall with a 16px glyph, 14px label and an optional count pill.
  Group headers are 34px tall, 11px SemiBold Faint, hidden when collapsed. Selected item:
  `SelectedBrush` background, 3px rounded accent bar on the left, accent icon, SemiBold label.
- **Page header:** white, padding 28/14/28/0, bottom hairline. Breadcrumb, then a 40px
  `AccentLight` rounded tile holding an 18px accent glyph beside the 22px Display title
  and 13px Muted description. Below it the command bar (quiet `CommandButton`s separated
  by a 1x20 `LineBrush` divider) with the search box right-aligned.
- **Status / info bar:** optional banner between header and body, margin 28/16/28/0,
  radius 4, padding 14/10, soft status background with matching border, glyph, message,
  link buttons, dismiss icon button.
- **Status bar:** 26px, `PageBrush`, top hairline, 12px Muted text both ends.
- **Blade:** 620px wide, docked right, white, left hairline, drop shadow, over a
  `#33000000` backdrop. Slides in from the right in 220 ms. Header (icon tile, 11px
  breadcrumb, 18px Display title, status pill and subtitle, topic chips, close button),
  optional busy strip (`AccentLight` background, 13px `AccentDark` text, progress bar),
  optional result message strip (soft status background), scrolling body, and a
  `PageBrush` footer holding the action buttons.
- **Settings drawer:** 440px, same construction as the blade with a `#22000000` backdrop.
- **Activity panel:** 350px, docked right inside the body (not floating), white, left
  hairline. Each task row has a 32px soft-status icon tile, title, status pill, detail,
  progress bar, time, and link actions.
- **Busy overlay:** page-coloured `#D9F7F7F7` veil with a centred 440px card (padding
  28/24): icon tile, 17px title, 13px Muted text, progress bar with percentage, 12px Faint
  footnote.
- **Dialogs:** 440 to 560px wide, `SizeToContent="Height"`, no resize, centred on owner,
  not in taskbar. White body (heading 20 SemiBold, prompt 13 Muted) over a `PageBrush`
  footer with a top hairline holding right-aligned Primary and Secondary buttons,
  `MinWidth 96`, 8px apart. The default button is `IsDefault`, Cancel is `IsCancel`.

---

## 7. Components

Each recipe lists the resting state, then hover / pressed / selected / disabled.

### Card (`Card` style, `Border`)
White, 1px `LineBrush`, radius 6, padding 20/18, `SnapsToDevicePixels`. 16px below each
card. Header: title 16 SemiBold with optional 12px Muted subtitle; status pill top-right;
action buttons to the right of that. Body is a two-column grid of label/value rows with
a 32px gutter, or a table, or both. Optional italic 12px Muted note at the bottom.

### Label / value row
Two columns: label (176px, 13px Muted, top aligned) and value (13px Ink, selectable
read-only `TextBox`, max 640px). A status row prefixes the value with an 8px dot and
colours the value with the status *text* colour. Rows are 9px apart. Blade rows are the
same with a 150px label column and 8px gap.

### KPI tile
A `Card` holding an 11px uppercase SemiBold Muted eyebrow, a 30px (or 24px for words)
Display SemiBold number optionally coloured by status text colour, a 12px Muted caption,
and a `LinkButton` ("View") bottom-right. Four across with 16px gutters.

### Section tile (`TileButton`)
316 x 120 white card, radius 6, padding 16/14. Left: 40px `AccentLight` tile with an 18px
accent glyph. Right: 15px SemiBold title, 12px Muted summary (wraps, max 36px tall),
bottom row of 8px dot plus 12px status text. Hover: accent border and `#FBFDFF` fill.

### Status pill
Soft status background, radius 12, padding 10/3, containing an 8px dot (fill colour),
6px gap, 12px SemiBold text in the status text colour. Smaller variants: radius 10,
padding 8/2, 11px text (blade header, findings severity); radius 9, padding 7/1, 10px
text (task rows).

### Count badge (nav)
`MinWidth 20`, height 20, radius 10, padding 6/0, `WarningSoft` background with
`WarningText` 11px SemiBold count. Switches to `CriticalSoft` / `CriticalText` when the
section has a critical finding. Hidden when the rail is collapsed.

### Buttons

| Style | Rest | Hover | Pressed / Selected | Disabled |
| --- | --- | --- | --- | --- |
| `PrimaryButton` | Accent fill, white 14 SemiBold, padding 18/7, radius 4 | `AccentDark` | `AccentDeep` | `LineBrush` fill, Faint text |
| `SecondaryButton` | White, 1px Faint border, Ink 14, padding 18/7, radius 4 | `HoverBrush` fill | | |
| `CommandButton` | Transparent, 36 tall, padding 10/0, 15px accent glyph + 13px Ink label, radius 4 | `HoverBrush` | `PressedBrush` | 45% opacity, Faint glyph |
| `CardActionButton` | `CommandButton` at 32 tall; `IsPrimary` turns it into a small filled accent button (padding 12/0, white SemiBold) | `AccentDark` | | `LineBrush` |
| `IconButton` | 32 x 32 transparent, 12px Muted glyph, radius 4 | `HoverBrush` | | |
| `TopBarButton` | 48 x 48 transparent, 16px white glyph, no radius | `TopBarHoverBrush` | | |
| `LinkButton` | Accent 13px text, no padding | Underline + `AccentDark` | | |
| `BladeButton` | White, 1px Faint border, 13px Ink, padding 14/7, margin 0/0/8/8, glyph + label | 88% opacity | | 45% opacity |
| `BladeButton` IsPrimary | Accent fill and border, white SemiBold | | | |
| `BladeButton` IsDestructive | White, `CriticalBrush` border, `CriticalText` text | | | |
| `BladeGroupHeader` | Transparent full-width row, padding 12/10, radius 6 | `HoverBrush` | Keyboard focus: `AccentLight` | |
| `BladeTopicChip` | `PageBrush`, 1px `LineBrush`, radius 9, padding 8/2, 10px Muted | `AccentLight` fill, accent border | | |
| `AppTabButton` | Transparent, padding 14/8, 14px Muted, 2px transparent underline | `HoverBrush` | Selected: accent underline, `AccentDark` SemiBold | |
| Filter chip | `PageBrush`, 1px `LineBrush`, radius 14, padding 12/5, 12px SemiBold Ink label + 11px Faint count | Accent border | Active: accent fill, white label, `#D8ECFB` count | |

Icons in buttons sit left of the label with an 8px gap. The glyph is passed through
`Tag` so the same style serves every command.

### Search box (`SearchBox`)
280 x 32, white, 1px Faint border, radius 4, 13px text. A 13px Muted search glyph in a
32px column on the left, Faint placeholder text (passed via `Tag`) that hides when the
box has text, and a small clear `IconButton` (26 x 26) right-aligned when it does. Hover:
Muted border. Focus: accent border, 2px on the bottom edge. Filtering is debounced 150 ms.

The large app search variant is a plain `TextBox` at 19px with padding 36/9/10/9,
`MinHeight 44`, `LineBrush` border, a 16px glyph overlaid at the left and a 15px Faint
placeholder.

### Data grid (`FluentDataGrid`)
White, 1px `LineBrush` border, no grid lines, column headers only, full-row selection,
auto column widths, clipboard copy includes headers.

- Header (`FluentColumnHeader`): `PageBrush`, 12px SemiBold Muted, padding 10/8, bottom
  hairline, left aligned. Hover `HoverBrush`. Sort shows a 9px accent chevron (E70E up,
  E70D down) to the right of the text. 6px invisible resize gripper.
- Row (`FluentRow`): white, `MinHeight 34`, `LineSoftBrush` bottom divider. Hover
  `HoverBrush`. Selected `AccentLight` (cells stay transparent so the row colour shows).
- Cell (`FluentCell`): padding 10/6, 13px Ink, no border, no focus visual.
- A status column shows an 8px dot then the text in the status text colour. Long paths
  trim with an ellipsis and surface the full text in a tooltip.
- A count line (12px Muted) sits 8px under the grid.

### Progress bar (`AccentProgress`)
4px tall, `LineSoftBrush` track, accent fill, radius 2, no border. Indeterminate mode
hides the fill and scales a second bar from 10% to 100% width over 1.2 s, auto-reversing
forever.

### Banners
- **Info / status bar:** soft background, matching border, radius 4, padding 14/10, 15px
  status glyph, 13px message, optional link buttons separated by a Faint middle dot, dismiss icon.
- **Error inside a page:** `CriticalSoft` background, radius 4, padding 14/10, red glyph
  (E783), `CriticalText` message.
- **Warning inside a card:** `WarningSoft`, radius 4, padding 12/8, 14px `WarningText`
  glyph (E7BA) and 12px text.

### Collapsible blade group
White card (radius 6, 10px below) whose entire header row is a `BladeGroupHeader` button:
11px Muted chevron (E70D collapsed / E70E expanded), optional 13px accent glyph, 13px
SemiBold title, 12px Muted one-line summary that fills the remaining width, 8px status
dot on the right. Body margin 14/2/14/10 holds choice rows, label/value sections, and a
wrap panel of `BladeButton`s.

### Choice row (blade)
`PageBrush` box, 1px `LineBrush`, radius 4, padding 14/10, 12px below. Columns: 136px
label (13 Muted), 32px tall combo box, small `PrimaryButton` (padding 14/5) to apply.

### Settings field (drawer)
13px SemiBold label, 12px Muted description, then a checkbox labelled "Yes", a 32px combo,
or a multi-line text box (64 to 120px tall, padding 8/6, `LineBrush` border). 18px between
fields.

### Target chip (app pages)
`PageBrush`, 1px `LineBrush`, radius 4, padding 10/6, margin 0/0/10/8. Checkbox, 13px
SemiBold label (trimmed, tooltip shows the full key), 11px Muted detail, 11px
`WarningText` note, optional remove `IconButton`.

---

## 8. Iconography

All glyphs come from Segoe Fluent Icons (falls back to Segoe MDL2 Assets). Use them as
text in a `TextBlock` with `FontFamily="{StaticResource IconFont}"`.

| Code | Meaning | Where |
| --- | --- | --- |
| E700 | Hamburger | Top bar nav toggle |
| E721 | Search | Search boxes |
| E711 | Close | Dismiss, close blade, clear search, remove |
| E72C | Refresh | Command bar |
| E896 | Download | Export PDF |
| E8E5 | Open file | Open last report |
| E713 | Settings | App page settings |
| E70E / E70D | Chevron up / down | Sort indicators, collapsible groups |
| E73E | Check mark | Success banner |
| E783 | Error | Error banner |
| E7BA | Warning | Warning banner |
| E7EF | Admin shield | Elevation pills |
| E77B | Contact | Avatar |
| E823 | History / activity | Activity toggle |
| E9D9 | Scan | Busy dialog |
| E708 / E706 | Moon / sun | Theme switch in the top bar (moon while light, sun while dark) |

Each navigation section and app supplies its own glyph; keep them at 16px in the rail and
18px in the 40px header tile.

---

## 9. Motion

| What | Duration | Easing | Notes |
| --- | --- | --- | --- |
| Blade slide-in | 220 ms | CubicEase, EaseOut | `TranslateTransform.X` from 620 to 0 on open; closes instantly |
| Indeterminate progress | 1.2 s, auto-reverse, forever | Linear | `ScaleX` 0.1 to 1 of a second accent bar |
| Everything else | none | | Hover, press and selection change instantly |

---

## 10. Print variant (QuestPDF report)

The PDF uses the same family of colours, shifted slightly darker so they survive print.

| Role | Hex |
| --- | --- |
| Accent | `#0078D4` |
| AccentDark | `#004E8C` |
| AccentDeep | `#00335C` |
| Ink | `#242424` |
| Muted | `#605E5C` |
| Faint | `#8A8886` |
| Line | `#E1DFDD` |
| Panel | `#F3F2F1` |
| PanelSoft | `#FAF9F8` |
| Good | `#107C10` |
| Warning (dot) | `#C19C00` |
| WarningText | `#8A6D00` |
| Critical | `#D13438` |
| Info | `#0078D4` |

- **Page:** A4, white. Body margins 42pt horizontal, 34pt vertical. Base text 9pt
  Segoe UI, line height 1.25.
- **Cover:** full-bleed `AccentDeep` hero 300pt tall, padding 48. A 10 x 28 accent block
  beside "DEVICE ADVISOR" (11pt SemiBold `#9CC9F0`, letter spacing 0.15), the title at
  30pt white, device name 20pt `#CFE6FA`, metadata line 10pt `#BBD7F0` with labels in
  `#8FB8DD`. Below the hero, "At a glance" KPI boxes (`PanelSoft`, 1pt `Line` border,
  padding 14, min height 78, 7.5pt uppercase label with 0.08 letter spacing, 11pt SemiBold
  value, 8pt Muted sub). Footer line 7.5pt Faint with the confidentiality note.
- **Running header:** 8.5pt, brand in `AccentDark` SemiBold, rest Muted, bottom hairline.
  **Footer:** 7.5pt Faint, top hairline, confidentiality note left and page numbers right.
- **Section title:** 4pt accent bar on the left, 18pt SemiBold `AccentDeep` title, 9pt
  Muted subtitle.
- **Card header:** `Panel` background, padding 6/10, 10.5pt SemiBold title, 8pt Muted
  subtitle, status dot and 8.5pt SemiBold status text right-aligned. Card body has a 1pt
  `Line` border and padding 10.
- **Tables:** 1pt `Line` border. Header row `Panel` background, SemiBold `AccentDeep`,
  padding 5/6. Body rows zebra `PanelSoft` / white, 0.5pt `Line` bottom border, padding
  3.5/6. Font size steps down with column count: 8.5pt (up to 4 columns), 7.8pt (5 to 6),
  7.2pt (7 or more). Critical cells are SemiBold.
- **Status dot:** 6pt SVG circle in the status colour, 4pt before the text.

---

## 11. Porting checklist

### To another WPF app
1. Copy `Styles/Light.xaml`, `Styles/Dark.xaml`, `Styles/Theme.xaml`,
   `Controls/Converters.cs` and `Services/ThemeService.cs`. Change the `xmlns:c`
   namespace in Theme.xaml and Dark.xaml to the new project's controls namespace.
2. Merge Light.xaml first and Theme.xaml second in `App.xaml`, call
   `ThemeService.Initialize(args)` before the main window is created and
   `ThemeService.Track(this)` in every window's constructor, and set the window-level
   properties from section 2. Reference palette brushes with `DynamicResource` only;
   a `StaticResource` brush will not follow a theme switch.
3. The styles bind to a few view-model properties. Provide them or delete the triggers:
   - `NavItemStyle`: `Glyph`, `Title`, `HasIssues`, `IssueCount`, `HasCritical`,
     `IsHeader` on the item; `IsNavCollapsed` on the window's `DataContext`.
   - `BladeButton`: `IsPrimary`, `IsDestructive`.
   - `CardActionButton`: `IsPrimary`.
   - `AppTabButton`: `IsSelected`.
   - `StatusToBrushConverter` expects a `RowStatus` enum with `None, Good, Warning,
     Critical, Info`.
4. Build the shell from section 6: dark 48px top bar, white 236/48 rail, white page
   header with command bar, grey body with 28/20 margins, 26px status bar.
5. Reuse the `Card`, `FluentDataGrid`, `SearchBox`, `PrimaryButton` /
   `SecondaryButton` and `CommandButton` styles before inventing anything new.

### To a web or other UI stack
The same tokens as CSS custom properties:

```css
:root {
  --font-app: "Segoe UI Variable Text", "Segoe UI", Arial, sans-serif;
  --font-display: "Segoe UI Variable Display", "Segoe UI", Arial, sans-serif;

  --accent: #0078D4;  --accent-dark: #005A9E;  --accent-deep: #004578;  --accent-light: #EFF6FC;
  --topbar: #1B1A19;  --topbar-hover: #323130;
  --page: #F7F7F7;    --card: #FFFFFF;
  --line: #E1DFDD;    --line-soft: #EDEBE9;
  --hover: #F3F2F1;   --pressed: #EDEBE9;      --selected: #EDEBE9;
  --ink: #201F1E;     --muted: #605E5C;        --faint: #8A8886;

  --good: #107C10;     --good-text: #0B6A0B;     --good-soft: #DFF6DD;
  --warn: #D9A300;     --warn-text: #835C00;     --warn-soft: #FFF4CE;
  --crit: #D13438;     --crit-text: #A4262C;     --crit-soft: #FDE7E9;
  --info: #0078D4;     --info-text: #005A9E;     --info-soft: #EFF6FC;

  --radius-control: 4px;  --radius-card: 6px;  --radius-pill: 12px;
  --shadow-float: 0 0 28px rgba(0,0,0,.18);
  --text-body: 14px;  --text-data: 13px;  --text-meta: 12px;  --text-eyebrow: 11px;
  --accent-fill: #0078D4;  --control: #FFFFFF;  --control-border: #8A8886;
}

:root[data-theme="dark"] {
  --accent: #479EF5;  --accent-dark: #7FBCF7;  --accent-light: #0E2235;  --accent-fill: #0F6CBD;
  --topbar: #000000;  --topbar-hover: #262626;
  --page: #0A0A0A;    --card: #151515;   --control: #1C1C1C;  --control-border: #4A4A4A;
  --line: #2B2B2B;    --line-soft: #212121;
  --hover: #232323;   --pressed: #2C2C2C;  --selected: #262626;
  --ink: #F0EFEE;     --muted: #A8A6A4;  --faint: #7D7B79;

  --good: #54B054;  --good-text: #6CCB5F;  --good-soft: #0F2A10;
  --warn: #F2C230;  --warn-text: #F5CF5A;  --warn-soft: #2E2408;
  --crit: #F1707B;  --crit-text: #FF99A4;  --crit-soft: #3B1418;
  --info: #479EF5;  --info-text: #7FBCF7;  --info-soft: #0E2235;
}
```

Fluent icon glyphs have no web equivalent by default; map them to Fluent UI System
Icons or another outline set at the same sizes.

---

## 12. Do and don't

**Do**
- Put every piece of content in a card on the page (white on grey; `#151515` on near-black in dark mode).
- Show status as dot + word + soft pill, using the three-value tokens.
- Keep one filled blue button per surface; make the rest quiet or secondary.
- Use eyebrows (11px uppercase SemiBold Muted) above big numbers.
- Make long values selectable read-only text rather than plain labels.
- Put destructive actions in control-coloured buttons with a red border, never red fill.
- Put a filled accent behind white text with `AccentFill`, and accent text or glyphs with `Accent`.

**Don't**
- Add a second accent or use colour decoratively.
- Use shadows on cards; only floating surfaces get one.
- Use Bold; SemiBold is the heaviest weight.
- Put borders on both a card and the grid inside it unless the grid is the card's body.
- Animate hover states or page transitions.
- Use pure grey (`#808080`-style) neutrals in light mode; stay on the warm Fluent ramp.
- Reference a palette brush with `StaticResource` or hard-code a colour in a style; it breaks dark mode.
