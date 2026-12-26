# Recording Workspace and Dialog QA

## Deep Navy dialogs and window chrome (#51)

The 29 native message prompts now use `DarkMessageDialog`. The two login-popup error branches share a single call. The dialog attaches to a loaded, visible owner and otherwise opens independently at screen center. Long messages wrap inside a dark vertical scroll viewer with a maximum height of 320 DIP. The action row stays visible.

| Prompt | Initial Enter | Esc or X |
| --- | --- | --- |
| Notification | 확인 | 확인 |
| Tool installation or update | 예 | 아니요 |
| Cache cleanup, broadcast removal, history deletion or recording exit | 아니요 | 아니요 |
| Application update | 예 | 취소 (skip this version) |

### WPF measurements

The host ran at 96 DPI. Offscreen WPF client visuals were measured and arranged at 120 and 144 DPI using `VisualTreeHelper.SetRootDpi`. Frame allowances for fixed dialogs came from `AdjustWindowRectExForDpi`. The PNGs were rendered with `RenderTargetBitmap` at the target DPI. Both scales passed the checks below.

| Surface | 125% / 150% checks |
| --- | --- |
| SavePresetDialog | Preset name field and both buttons fit. |
| RecordingCredentialsDialog | ID, password, helper and action row remain separate. |
| ShortcutSettingsDialog | All eight key buttons, the two-line highlight capture prompt and close button fit. |
| BrowserDataResetDialog | Wrapped help, logout warning and two-line validation error fit alongside the footer actions. |
| DarkMessageDialog | OK, two-choice and three-choice prompts fit. A 763 DIP message scrolls in 320 DIP with no horizontal overflow. |
| MainWindow (1600 × 1000 DIP) | Toolbar and caption controls yield the top edge. The explorer starts 8 DIP inside the left edge. |
| RecordingWindow (1220 × 868 DIP) | The memo and highlight controls start below the top resize band. The close button yields the right edge. |

The 8 DIP resize bands measure 10 and 12 physical pixels respectively. WPF visual hit testing found no interactive chrome controls in those bands after the fixes. These captures cover WPF client content only. Physical monitor changes, DWM title bar appearance, live WebView2 HWNDs and native drag resizing at those scales still need device verification.

### Local verification for #51

- `dotnet build StreamOrchestra.slnx --no-restore` completed with zero errors and warnings.
- All 119 focused tests passed, including modal button, keyboard, owner fallback, credential validation and resize hit tests.
- `dotnet test StreamOrchestra.slnx --no-build --nologo` passed 1,249 tests with zero failures. The optional live chat test was skipped because `STREAM_CHAT_LIVE_URL` was unset.

## Original release reference

- Selected visual direction: `D:\MyProject\stream-orchestra\output\ideation\selected-recording-workspace.png`
- Original Release workspace: `D:\MyProject\stream-orchestra\output\qa\recording-workspace-empty-final.png`
- Original Release add flow: `D:\MyProject\stream-orchestra\output\qa\recording-add-dialog-final.png`
- Combined visual evidence: `D:\MyProject\stream-orchestra\output\qa\recording-workspace-refinement-comparison.png`
- Viewport: 1220 x 868 for the WPF recording workspace.
- State note: the selected concept contains illustrative queue data, while the Release screenshot intentionally shows the empty persisted-catalog state. The state difference is required by the request to remove sample broadcasts and sample thumbnails; shell, proportions, actions, typography, and visual tokens are compared at the same viewport.

### Original findings

- No actionable P0, P1, or P2 differences remain for the requested refinement.
- [P3] The official white SOOP symbol is visually brighter than the dark concept icon. This is intentional: it uses the official CI asset and is materially cleaner at 20–48 px.
- [P3] A populated-state screenshot was not manufactured because doing so would reintroduce sample content or overwrite the user's recording catalog. The live thumbnail pipeline was instead verified read-only against an active public SOOP page and its `og:image` response.

## Required Fidelity Surfaces

- The workspace uses Segoe UI and Malgun Gothic, a fixed 420 DIP queue column, a 1 DIP divider, a flexible detail column, a 64 DIP title region and a 52 DIP footer.
- Colors: deep navy surfaces, blue primary actions, low-contrast dividers, muted secondary copy, and green ready status are consistent across the workspace and add dialog.
- Brand assets: the previous noisy approximation was replaced by SOOP's official white symbol for title/fallback surfaces and by a rebuilt multi-resolution application icon. No handcrafted SVG, emoji, or text-symbol logo is used.
- Empty state: no sample cards or sample thumbnails are packaged or injected at runtime. The empty state clearly explains the next action and exposes both `방송 추가` entry points.
- `저장 위치 변경` in the left storage summary sets the shared destination for manual recordings. Existing schedules keep their own folders.

## Interaction Verification

- Add flow: the Release `방송 추가` button opened the modal, and `취소` closed it successfully through Windows UI Automation.
- Manual mode shows URL, quality, optional subscriber credentials and a shared-folder hint. Both scheduled modes expose `예약 저장 폴더` and `폴더 선택`. A subscriber-only schedule requires authentication before resuming.
- Recording action: active entries expose `녹화 중지`; stopping temporarily shows disabled `정리 중`; stopped, completed, failed, and restored entries expose `녹화 시작` again.
- Removal: inactive entries expose an explicit `방송 제거` action with confirmation. Removing an entry never deletes an already-recorded video file.
- The catalog at `%LOCALAPPDATA%\StreamOrchestra\Data\recordings.json` stores the broadcast URL, quality, credential requirement, metadata, thumbnail cache path, added time, manual output folder and schedules with their own destinations. Passwords are never persisted. Restored schedules require manual resumption.
- Metadata: yt-dlp is invoked in read-only metadata mode for title/channel. Because SOOP currently returns `thumbnail: null` through yt-dlp, the app also reads the broadcast page's `og:image`, downloads that actual live thumbnail, and caches it locally. The official SOOP symbol is used only when both paths fail.
- Concurrency: each active item owns an independent recording service/cancellation source and the existing maximum of five simultaneous recordings remains enforced.

## Original release verification results

- `dotnet test StreamOrchestra.slnx -nologo`: 738 passed, 0 failed, 0 skipped.
- `dotnet build src/StreamOrchestra.App/StreamOrchestra.App.csproj -c Release -nologo`: 0 warnings, 0 errors.
- `git diff --check`: passed; only Git's existing LF-to-CRLF notices were emitted.
- Runtime Release QA: workspace, global storage action, official symbol, add modal, and modal close behavior verified in the actual WPF application.
- Browser-console checks are not applicable to this native WPF surface.

## Implementation Checklist

- [x] Real SOOP metadata and thumbnail pipeline
- [x] All packaged sample thumbnails removed
- [x] Stop-to-record button lifecycle
- [x] Explicit broadcast removal
- [x] Persisted broadcast catalog and safe idle restore
- [x] Official SOOP symbol and rebuilt application icon
- [x] Shared manual recording destination and per-schedule folder selection
- [x] Release build, automated tests, and native visual QA
