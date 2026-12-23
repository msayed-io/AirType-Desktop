# Floating Indicator Function Inventory

## Scope and checkpoint

This inventory records the behavior of the pre-replacement `FloatingIndicatorWindow` at commit `ea5b158` (`chore: checkpoint before voice orb replacement`). It is an audit artifact only; no replacement implementation is included here.

## Existing behavior

| Function | Existing implementation | Location | Replacement binding required |
|---|---|---|---|
| Show floating capsule | `HideToIndicator()` calls `_indicator.SetState(...)`, `_indicator.Show()`, then hides `MainWindow` | `MainWindow.xaml.cs` | New orb must be shown through the same host lifecycle |
| Restore main window | A click on the orb raises `Clicked`; handler calls `RestoreFromIndicator()` | `FloatingIndicatorWindow.xaml.cs`, `MainWindow.xaml.cs` | New orb click must preserve restore behavior |
| State synchronization | `MainWindow` forwards `MainViewModel.State` to `_indicator.SetState(...)` | `MainWindow.xaml.cs` | Preserve all existing `UiState` mapping semantics |
| Streaming activity pulse | `StatsText` property changes call `_indicator.PulseActivity()`; pulse only runs when state is `Streaming`/`Resync` | `MainWindow.xaml.cs`, `FloatingIndicatorWindow.xaml.cs` | Must not invent activity when there is no real source event |
| Idle/streaming visual state | `SetState` maps only `Streaming` and `Resync` to active waveform mode; all other states are inactive/rest | `FloatingIndicatorWindow.xaml.cs` | Any old states without a reference equivalent must be shown for decision rather than invented |
| Dragging | Mouse down captures the root; mouse move changes `Left`/`Top`; mouse up releases capture | `FloatingIndicatorWindow.xaml.cs` | Preserve drag behavior unless the new reference explicitly changes it |
| Initial placement | `PositionBottomRight()` places the window at work-area right minus 18 DIP and bottom minus 6 DIP | `FloatingIndicatorWindow.xaml.cs` | Preserve host placement unless explicitly changed |
| Always above other windows | `Topmost=True` | `FloatingIndicatorWindow.xaml` | Preserve host-level topmost behavior |
| Transparent host window | `WindowStyle=None`, `AllowsTransparency=True`, transparent background, no taskbar entry | `FloatingIndicatorWindow.xaml` | New host must remain frameless and avoid a rectangular backdrop |
| No taskbar button | `ShowInTaskbar=False` | `FloatingIndicatorWindow.xaml` | Preserve |
| Non-activating show | `ShowActivated=False` | `FloatingIndicatorWindow.xaml` | Preserve if compatible with the new interaction model |
| Click target | Entire transparent root grid handles mouse-up; click restores only when no drag occurred | `FloatingIndicatorWindow.xaml`, `.xaml.cs` | Preserve click-vs-drag distinction |
| Shutdown cleanup | `MainWindow.Closed` and explicit shutdown hide/close the indicator | `MainWindow.xaml.cs` | New host must close cleanly |
| Minimized/hidden restoration | If state is no longer `Streaming` and the main window is hidden while the indicator is visible, the main window is restored | `MainWindow.xaml.cs` | Preserve lifecycle behavior |
| Keyboard shortcuts | No shortcut is owned by `FloatingIndicatorWindow`; existing global shortcuts belong to `GlobalHotkeyManager` and ViewModel commands | `src/LiveTypeBridge.Core/Input`, `MainViewModel.cs` | No capsule-specific shortcut exists to transfer |
| Start/stop recording | Not present. The old capsule does not open, own, or stop a microphone/audio session | Entire repository audit | Reference's real-microphone waveform requires a new capability; must not be claimed as transferred from old behavior |
| Mute state | Not present in old capsule or UI state enum | Repository audit | No old counterpart; requires product decision before inventing a visual state |
| Processing/error visual state | `UiState.Error`, paused, emergency, and ready states are sent to `SetState`, but the old capsule renders all non-streaming states with the same rest appearance | `MainViewModel.cs`, `FloatingIndicatorWindow.xaml.cs` | Reference has no explicit mapping for these; do not invent one without approval |
| Position persistence | No position persistence exists; drag changes only current `Left`/`Top` | `FloatingIndicatorWindow.xaml.cs` and settings audit | There is no old saved-position behavior to preserve |
| Menus/context menus | None | XAML and code-behind audit | No menu behavior exists |
| Images/assets | No image assets; visual is WPF `PillBorder`, gradient, shadow, highlight, and five bars | `FloatingIndicatorWindow.xaml` | All old rendering must be removed, not mixed with the new component |

## Old visual/animation elements to remove completely

- `PillBorder` body and `HeroGradient` background.
- Blue `AccentHoverBrush` border.
- `Elevation.Indicator` drop shadow.
- White top highlight strip.
- WPF `ScaleTransform` bars and the old 140 ms sine burst.
- Fixed 52x38 outer host and 48x34 inner body tokens.
- `SetWaveRestState`, `AnimateActivityBurst`, and the `_activityRelease` timer.

## Reference-required capabilities absent from the old capsule

1. Real microphone acquisition and FFT band analysis.
2. Adaptive noise floor and the exact attack/release envelope.
3. Snell/refraction displacement map and chromatic offsets.
4. Capturing content behind a topmost WPF window while excluding the capsule itself.
5. Pixel-accurate specular rim rasterization at 100%, 150%, and 200% scale.
6. Production screenshot and microphone verification on Windows.

These are not safe to fake or silently approximate under the supplied acceptance criteria.
