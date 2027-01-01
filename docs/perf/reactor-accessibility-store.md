# Reactor preview.17 Expansion: External Store, Accessibility & MemoCells Audit

Target package pinned in `src/Directory.Packages.props`:
`Microsoft.UI.Reactor` / `Microsoft.UI.Reactor.Advanced` **`0.1.0-preview.17`** (`net10.0-windows10.0.22621\Reactor.dll`).
(`preview.16` and `preview.18` also exist in the local NuGet cache; all signatures below were verified directly against `preview.17` via `ilspycmd`.)

## 1. Verified `preview.17` API Signatures

All three hooks (`UseExternalStore`, `UseReducedMotion`, `UseHighContrast`) live directly on `Microsoft.UI.Reactor.Core.Component`:

```csharp
protected TSnapshot UseExternalStore<TSnapshot>(
    Func<Action, Action> subscribe,
    Func<TSnapshot> getSnapshot,
    IEqualityComparer<TSnapshot>? comparer = null)

protected bool UseReducedMotion()
protected bool UseHighContrast()
protected string? UseHighContrastScheme() // mutually exclusive with duplicate UseHighContrast() slots if avoiding redundant WinRT subscriptions
```

Verified runtime contracts from `RenderContext` / `Reconciler`:
- **`UseExternalStore`**:
  - Uses `UseReducer(0, threadSafe: true)` internally; `Reconciler`'s `_requestRerender` marshals onto `OwningDispatcher ?? ReactorApp.UIDispatcher` via `TryEnqueue`, so background-thread events are UI-thread safe without manual `DispatcherQueue` boilerplate.
  - `subscribe` is the `UseEffect` dependency; callers **must** pass a stable `static readonly` delegate or cached delegate to avoid unsubscribe/resubscribe churn on every render.
  - `getSnapshot` **must** return a value/reference that compares equal when unchanged (we use `readonly record struct` or `string`) to avoid render loops.
- **`UseReducedMotion()` / `UseHighContrast()`**:
  - Built-in hooks already wrap `new UISettings()` / `new AccessibilitySettings()` in `try/catch` and return `false` when unavailable.
  - **Scaling trade-off discovered**: each call allocates its own `UISettings` (and `AccessibilitySettings`) COM listener. That is ideal for low-cardinality singleton components (settings cards), but wasteful for high-cardinality list/grid cards (e.g. 50–100 live `VideoCardBody` instances).
  - For high-cardinality cards, `ReactiveComponentBase` exposes `UseAccessibilityPreferences()` backed by `UseExternalStore` over **1 shared process-wide** `SystemAccessibilityStore` (`1 UISettings` + `1 AccessibilitySettings`, guarded by `System.Threading.Lock`).
- **`UseMemoCellsByKey`** (`Microsoft.UI.Reactor.Hooks.ComponentUseMemoCellsExtensions`):
  ```csharp
  public static Element[] UseMemoCellsByKey<T, TKey>(
      this Component component,
      IReadOnlyList<T> items,
      Func<T, TKey> keySelector,
      Func<T, int, Element> builder,
      params object[] dependencies)
      where T : notnull where TKey : notnull
  ```
  - Compares `object.Equals(val, current.Items[prevIndex])` after looking up `keySelector(val)`.
- **`UseInfiniteResource`** (`Microsoft.UI.Reactor.Core.Component`):
  ```csharp
  protected InfiniteResource<TItem> UseInfiniteResource<TItem, TCursor>(
      Func<TCursor?, CancellationToken, Task<Page<TItem, TCursor>>> fetchPage,
      object[] deps,
      InfiniteResourceOptions? options = null)
  ```
- Verified fluent extensions used (`ElementExtensions`): `WithBorder<T>(Brush, double = 1.0)`, `CornerRadius<T>(CornerRadius)`, `IsHitTestVisible<T>(bool = true)`, `Opacity<T>(double)`.
- Verified WinUI 3 system high-contrast brush keys (`Microsoft.WinUI\Themes\generic.xaml`): `SystemColorWindowColorBrush`, `SystemColorWindowTextColorBrush`, `SystemColorHighlightColorBrush`, `SystemColorHighlightTextColorBrush`.

## 2. Production Pilots Implemented

| File | Feature(s) | Exact Change |
| --- | --- | --- |
| `src/Desktop/BiliCopilot.UI/Reactor/ReactiveComponentBase.cs` | Shared `UseExternalStore` accessibility store + contrast brush helper | Added `AccessibilityPreferences` (`readonly record struct`), `SystemAccessibilityStore` (single `UISettings` + `AccessibilitySettings`, `Lock`-guarded, `AnimationsEnabledChanged` supported on `TargetPlatformMinVersion=10.0.19041.0`), `UseAccessibilityPreferences()`, and `ResolveContrastBrush(...)`. Left `UseUiFonts()` intact so provided-context fast path avoids extra `SettingsToolkit`/`DirectWriteOpsz` calls. |
| `src/Desktop/BiliCopilot.UI/Reactor/QualityUnlockQuotaCard.cs` | `UseExternalStore` + `UseHighContrast` | Replaced manual `_version` + `UseState(0)` + `UseEffect` + `DispatcherQueue` handler with `UseExternalStore(SubscribeQuota, ReadQuotaSnapshot)` using `static readonly` delegates and immutable `QuotaSnapshot` (`readonly record struct`). Kept initial `RefreshQuotaAsync()` in a mount-only `UseEffect`. Wired `UseHighContrast()` for outer card border, opaque `SystemColorHighlightColorBrush`/`SystemColorWindowTextColorBrush` progress bar, bordered track, and full `1.0` text opacity. |
| `src/Desktop/BiliCopilot.UI/Reactor/Http3ExperimentCard.cs` | `UseExternalStore` + `UseHighContrast` | Migrated HTTP/3 metrics readout out of `UseReducer` into `UseExternalStore(Http3MetricsStore.Subscribe, Http3MetricsStore.GetSnapshot)`. Because `Http3Metrics` (`Services/Http3Experiment.cs`, outside ownership) has no push event, `Http3MetricsStore` runs a ref-counted 2s `DispatcherQueueTimer` **only while mounted** (0 timer work when unmounted, 0 re-renders when summary string is unchanged) plus immediate `NotifyChanged()` on Reset/Probe/Toggle/Refresh. Wired `UseHighContrast()` for badge, host table, error foreground, outer card border, and secondary text opacity (`1.0`). Zero extra brush allocations in non-HC mode. |
| `src/Desktop/BiliCopilot.UI/Reactor/VideoCardBody.cs` | `UseAccessibilityPreferences()` (`ReducedMotion` + `HighContrast`) | Mounted by `VideoCardReactorHost.cs:102` on live video cards. Stops `AiMarqueeBorder`'s 33ms timer (`IsActive = _viewModel.IsAiRecommended && !a11y.ReducedMotion`) in both factory and updater; swaps rainbow marquee for a static 2px `SystemColorHighlightColorBrush` border (`IsHitTestVisible(false)`) in High Contrast mode; updates `DurationBadge` and `RecommendReason` badge to system HC brushes + 1px borders. |
| `src/Desktop/BiliCopilot.UI/Reactor/MomentVideoCard.cs` | `UseAccessibilityPreferences()` (`HighContrast`) | Mounted by `VideoMomentPresenter.xaml.cs:171` on live video moment cards. Upgraded base class `Component` → `ReactiveComponentBase`. Updated "最近打开" badge and XAML `CreateDurationBadge` to use system HC brushes + 1px border (appending `-hc` to cover `TypeKey` so live HC toggles rebuild the badge cleanly). |

## 3. Audit Matrix: `UseMemoCellsByKey` & `UseInfiniteResource`

Existing `UseMemoCellsByKey` adopters (verified): `AdSkipLogOverlay.cs`, `SettingsShell.cs`, `VideoChapterPanel.cs`.

| File | Current Pattern | `UseMemoCellsByKey` Fit | `UseInfiniteResource` Fit | Action |
| --- | --- | --- | --- | --- |
| `MomentWaterfall.cs` | `UseMemo(PartitionColumns)` → 1–3 `XamlHostElement` columns holding XAML `StackPanel`s synced imperatively via `ReferenceEquals(card.Tag, items[i])` + `stale.ViewModel = null` + `IsRefreshing` guard + `MomentSentinelPager`. | **No** — wrapping 1–3 mutable `List<MomentItemViewModel>` buckets misses `object.Equals` on every change; converting `StackPanel` cards to Reactor `VStack` risks breaking image-cancellation, recycling, sentinel reveal, and shimmer refresh state. | **No** — pager + VM already handle reveal/fetch reliably; rewriting adds risk for zero user win. | Left untouched intentionally. Optional future cleanup: replace manual `_version`/`UseState`/`UseEffect` collection hook with `ReactiveComponentBase.UseCollectionSubscription`. |
| `FavoritesSectionList.cs` *(read-only)* | Small sidebar (< 50 folders) using keyed child components (`Component<FavoriteSectionRow, ...>.WithKey(key)`) with local hover state and `_rows` + manual `DetachFromParent` guard against Reactor pool `0x80070057`. | **Marginal / Skip** — row state is already isolated via keyed child components; modifying risks breaking the `DetachFromParent` lifecycle invariant. | **No** — single-shot folder list, not cursor-paginated. | No change recommended. |
| `PageShells.cs` *(read-only)* | `ViewLaterShell`, `HistoryShell`, `FavoritesShell`, `LivePartitionShell` hosting long-lived XAML controls keyed by `TypeKey = control.GetType().Name`. | **No** — no Reactor item lists in shells. | **No** — pagination owned by hosted XAML bodies/VMs. | No change recommended. |
| `VideoSidePanels.cs` *(read-only, outside ownership)* | `VideoPartsPanel` (`BuildList` & `BuildIndexGrid`), `VideoSeasonPanel` (`VisibleItems`), `VideoPlaylistPanel` (`Items`) all loop and wrap each item in per-item `Memo(...)`. | **Yes (future follow-up)** — strong candidates to follow `VideoChapterPanel.cs`'s `UseMemoCellsByKey` pattern. Caveat: `VideoPartsPanel` conditionally switches `BuildIndexGrid`/`BuildList`, so hoist hooks above the branch or split into two components to keep hook order unconditional. | **No** — `VideoPartsPanel`/`VideoPlaylistPanel` are single-load lists; `VideoSeasonPanel` does client-side reveal in batches of 6 over loaded VM items. | Documented only (outside Track 3 file ownership). |

## 4. Verification & Build Notes

- Parent coordinator runs the single serial `Bili.Copilot.sln` build and app smoke test (per parallel-agent rule; not run here).
- Double-checked:
  - Hook order is unconditional at the top of `Render()` in all 5 modified components.
  - All new `public`/`protected` members in `ReactiveComponentBase.cs` carry full XML doc comments (`CS1573` safe).
  - No `<NoWarn>` or `#pragma warning disable` added.
  - Uses `System.Threading.Lock` (no `object` lock monitors).
  - Unused `using Microsoft.UI.Dispatching;` removed from `QualityUnlockQuotaCard.cs`.
  - No changes to `Services/*`, `SettingsShell.cs`, `SettingsCards.cs`, `src/Native/*`, or `Bili.Copilot.sln`.
