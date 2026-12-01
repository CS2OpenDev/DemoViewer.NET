#region

using System.Net;
using CS2DemoKit.Analysis.Diagnostics;
using DemoViewer.NET.Extensions.Loading;
using DemoViewer.NET.Extensions.Manifest;
using DemoViewer.NET.Services.DemoProcessing;
using DemoViewer.NET.ViewModels.Diagnostics;
using Microsoft.Extensions.Logging;

#endregion

namespace DemoViewer.NET.Extensions.Updates;

/// <summary>
///     Checks each extension's feed, downloads a newer version and stages it where the loader reads; lists
///     the first-party extensions this build can install but does not have, and installs them the same way.
///     It loads nothing: a staged copy is picked up by <see cref="ExtensionLoader.Resolve" /> or
///     <see cref="ExternalExtensions.Resolve" /> at the next start. Every network and disk step runs as a
///     queue item, at user priority when a click asked for it and at background priority for the launch-time
///     automatic stage, and every failure is a state or a result, never an exception.
///     <para>
///         <see cref="IsOffered" /> is the one predicate that decides whether a published version is
///         offered; <see cref="DefaultIsOffered" /> unless the constructor is given another.
///     </para>
/// </summary>
public sealed class ExtensionUpdateService
{
    /// <summary>The queue owner tag every item here carries.</summary>
    public const string Owner = "extensions";

    private readonly string _extensionsDirectory;
    private readonly ExtensionHostInfo _host;
    private readonly ITrustPolicy _trust;
    private readonly ITrustPolicy _installTrust;
    private readonly IExtensionFeedClient _client;
    private readonly Func<string, Uri> _feedUrl;
    private readonly IDemoProcessingQueue? _queue;
    private readonly IReadOnlyList<string> _catalogue;
    private readonly IReadOnlyList<string> _shippedIds;
    private readonly IReadOnlyList<LoadOutcome> _externalRejected;
    // Folders a stage emptied of the copy that was in them. The launch's refusals are a list made once, and
    // what a later stage puts in one of these folders is not the copy the launch refused. Under _sync.
    private readonly HashSet<string> _replaced = new(StringComparer.FromComparison(PathComparison));
    // Two stages of one entry share the .staging paths, so stages run one at a time: each waits for the
    // tail of the chain and the second then finds the first's result, not its files.
    private readonly Lock _stageSync = new();
    private Task _stageTail = Task.CompletedTask;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, ExtensionUpdateState> _last = new(StringComparer.Ordinal);
    private IReadOnlyList<InstallableExtension>? _lastCatalogue;
    // Each catalogue id's feed answer at the last check, without the disk: Reassess combines it with the disk now.
    private readonly Dictionary<string, InstallableStatus> _feedSide = new(StringComparer.Ordinal);

    /// <param name="configRoot">The config root; <c>extensions/</c> under it is the only tree touched.</param>
    /// <param name="statuses">Every declared pack with its verdict (<see cref="FeaturePacks.Statuses" />); the running versions.</param>
    /// <param name="host">What this app provides, for the compatibility check.</param>
    /// <param name="trust">The loader's trust policy for a staged update of a shipped pack, asked about the unpacked directory before it is installed.</param>
    /// <param name="client">The network.</param>
    /// <param name="feedUrl">Each pack id's feed URL (<see cref="ExtensionFeedSource.Resolve" />).</param>
    /// <param name="queue">The processing queue, or null to run on the pool.</param>
    /// <param name="isOffered">The offer predicate; null is <see cref="DefaultIsOffered" />.</param>
    /// <param name="installTrust">
    ///     The policy that judges everything that is not an update of a shipped pack: a catalogue install, an
    ///     update of an installed pack, and every automatic stage. Null is <see cref="SignedTrustPolicy" />
    ///     over <see cref="PublisherKeys.Current" />: signed only, whatever the user allowed.
    /// </param>
    /// <param name="catalogue">The installable first-party ids; null is <see cref="FirstPartyCatalog.Ids" />.</param>
    /// <param name="externalRejected">The copies this launch refused (<see cref="FeaturePacks.ExternalRejected" /> when null), so a catalogue entry on disk that did not load says why.</param>
    /// <param name="shippedIds">
    ///     The ids this build ships (<see cref="FeaturePacks.ShippedIds" /> when null). Never listed and never
    ///     removed, whatever <paramref name="statuses" /> holds: safe mode runs with no status for them.
    /// </param>
    public ExtensionUpdateService(
        string configRoot, IReadOnlyList<PackStatus> statuses, ExtensionHostInfo host, ITrustPolicy trust,
        IExtensionFeedClient client, Func<string, Uri> feedUrl, IDemoProcessingQueue? queue = null,
        Func<ExtensionFeedEntry, ExtensionHostInfo, bool>? isOffered = null, ITrustPolicy? installTrust = null,
        IReadOnlyList<string>? catalogue = null, IReadOnlyList<LoadOutcome>? externalRejected = null,
        IReadOnlyList<string>? shippedIds = null)
    {
        ArgumentNullException.ThrowIfNull(configRoot);
        ArgumentNullException.ThrowIfNull(statuses);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(trust);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(feedUrl);
        _extensionsDirectory = Path.GetFullPath(ExtensionLoader.ExtensionsDirectory(configRoot)!);
        Statuses = statuses;
        _host = host;
        _trust = trust;
        _installTrust = installTrust ?? new SignedTrustPolicy();
        _client = client;
        _feedUrl = feedUrl;
        _queue = queue;
        _catalogue = catalogue ?? FirstPartyCatalog.Ids;
        _shippedIds = shippedIds ?? FeaturePacks.ShippedIds;
        _externalRejected = externalRejected ?? FeaturePacks.ExternalRejected;
        IsOffered = isOffered ?? DefaultIsOffered;
    }

    private static ILogger Log => DiagnosticsLog.CreateLogger(AppLog.ExtensionsCategory);

    // Windows and macOS file systems fold case by default; a path there is the same path in any case.
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>How long a check result stands before opening Settings checks again.</summary>
    public static TimeSpan AutoCheckInterval { get; } = TimeSpan.FromHours(1);

    /// <summary>
    ///     Whether a check is due: nothing was ever recorded, or the last one is at least
    ///     <see cref="AutoCheckInterval" /> ago. A clock that moved backwards reads as due as well.
    /// </summary>
    public static bool IsCheckDue(DateTimeOffset? lastCheckUtc, DateTimeOffset now) =>
        lastCheckUtc is not { } last || now - last >= AutoCheckInterval || last > now;

    /// <summary>
    ///     Whether a published version may be offered to this app. This is
    ///     <see cref="DefaultIsOffered" /> unless the constructor is given another.
    /// </summary>
    public Func<ExtensionFeedEntry, ExtensionHostInfo, bool> IsOffered { get; }

    /// <summary>The packs this service knows, as handed in.</summary>
    private IReadOnlyList<PackStatus> Statuses { get; }

    /// <summary>Runs in a stage after the removal check, before the new version is moved in. Test seam.</summary>
    internal Action? AfterRemovalCheck { get; set; }

    /// <summary>
    ///     The most recent state of every extension that has been checked this run, in declaration order;
    ///     empty before any check. Settings seeds its rows from this when it opens within the hour.
    /// </summary>
    public IReadOnlyList<ExtensionUpdateState> LastStates
    {
        get
        {
            lock (_sync)
            {
                List<ExtensionUpdateState> states = [];
                foreach (PackStatus status in Statuses)
                {
                    if (_last.TryGetValue(status.Pack.Id, out ExtensionUpdateState? state))
                    {
                        states.Add(state);
                    }
                }

                return states;
            }
        }
    }

    /// <summary>The most recent state of <paramref name="packId" />, or null when it has not been checked this run.</summary>
    public ExtensionUpdateState? LastState(string packId)
    {
        ArgumentNullException.ThrowIfNull(packId);
        lock (_sync)
        {
            return _last.GetValueOrDefault(packId);
        }
    }

    /// <summary>What the last <see cref="CheckCatalogueAsync" /> of this run found, or null before the first.</summary>
    public IReadOnlyList<InstallableExtension>? LastCatalogue
    {
        get
        {
            lock (_sync)
            {
                return _lastCatalogue;
            }
        }
    }

    /// <summary>The copies this launch refused, as handed in.</summary>
    public IReadOnlyList<LoadOutcome> ExternalRejected => _externalRejected;

    /// <summary>
    ///     The catalogue as Settings lists it now: the last check's feed answers with the disk read again, so
    ///     an Install or Remove since that check shows. Before the first check of the run, the catalogue ids
    ///     with a copy on disk, so a refused copy is listed without asking any feed.
    /// </summary>
    public IReadOnlyList<InstallableExtension> CurrentCatalogue()
    {
        if (LastCatalogue is { } last)
        {
            return [.. last.Select(Reassess)];
        }

        List<InstallableExtension> onDisk = [];
        foreach (string id in _catalogue.Where(id => !IsShippedOrDeclared(id)))
        {
            LoadOutcome? rejected = RejectedOnDisk(id);
            SemVersion? staged = HighestStaged(id, above: null);
            if (rejected is not null || staged is not null)
            {
                onDisk.Add(new InstallableExtension(id, rejected?.Manifest?.Name ?? FirstPartyCatalog.NameOf(id), null, null, null, staged,
                    rejected, Derive(rejected, staged, InstallableStatus.Removed)));
            }
        }

        return onDisk;
    }

    /// <summary>
    ///     True when <paramref name="outcome" /> is a copy the catalogue lists (its folder is a catalogue id this
    ///     build neither ships nor has loaded), so Settings shows it there and not among the third-party ones.
    /// </summary>
    public bool ListsInCatalogue(LoadOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        string id = IdFolderOf(outcome.Directory);
        return _catalogue.Contains(id, StringComparer.Ordinal) && !IsShippedOrDeclared(id);
    }

    /// <summary><paramref name="entry" /> with what is on disk read again; the feed's answer is the last check's.</summary>
    public InstallableExtension Reassess(InstallableExtension entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        InstallableStatus? feedSide;
        lock (_sync)
        {
            feedSide = _feedSide.TryGetValue(entry.Id, out InstallableStatus known) ? known : null;
        }

        SemVersion? staged = HighestStaged(entry.Id, above: null);
        LoadOutcome? rejected = RejectedOnDisk(entry.Id);
        // No feed answer is known for an entry listed from the disk alone.
        feedSide ??= entry.Status is InstallableStatus.NotLoaded or InstallableStatus.PendingRestart
            ? InstallableStatus.Removed
            : entry.Status;
        InstallableStatus status = Derive(rejected, staged, feedSide.Value);
        return entry with { Staged = staged, Rejected = rejected, Status = status };
    }

    /// <summary><see cref="PackCompatibility.Check" /> accepts the entry's manifest.</summary>
    public static bool DefaultIsOffered(ExtensionFeedEntry entry, ExtensionHostInfo host)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(host);
        return PackCompatibility.Check(entry.Manifest, host).IsCompatible;
    }

    /// <summary>
    ///     A staged version newer than the running copy that the loader would take at the next start: the
    ///     highest under <c>extensions/&lt;id&gt;/</c> above the running version that passes the compatibility
    ///     check, passing over a copy this launch's trust check refused. Null when none, when the running copy's
    ///     version is unknown, or when a copy above it failed to load this launch and is still on disk: the next
    ///     start chooses that one again and falls back to the bundled copy.
    /// </summary>
    public SemVersion? PendingVersion(string packId)
    {
        ArgumentNullException.ThrowIfNull(packId);
        PackStatus? status = Statuses.FirstOrDefault(s => string.Equals(s.Pack.Id, packId, StringComparison.Ordinal));
        if (status?.Manifest is not { } manifest)
        {
            return null;
        }

        return HighestStaged(packId, manifest.Version, asTheLoaderChooses: true);
    }

    /// <summary>True when <c>extensions/&lt;id&gt;/</c> carries the removal marker: Remove was pressed and the next start deletes it.</summary>
    public bool IsMarkedForRemoval(string packId)
    {
        ArgumentNullException.ThrowIfNull(packId);
        string marker = ExtensionStaging.RemovalMarkerPath(_extensionsDirectory, packId);
        return ExtensionStaging.IsInside(_extensionsDirectory, marker) && File.Exists(marker);
    }

    /// <summary>True when any extension has a staged version waiting for a restart.</summary>
    public bool PendingRestart => Statuses.Any(s => PendingVersion(s.Pack.Id) is not null);

    // The highest compatible version of packId under extensions/<id>/, above a floor when one is given.
    // asTheLoaderChooses walks down as ExtensionLoader.Select does: a copy this launch refused before loading it
    // is refused again and passed over, but one that failed to load is chosen again, and the loader does not
    // look below it, so nothing lower is pending while it is on disk.
    private SemVersion? HighestStaged(string packId, SemVersion? above, bool asTheLoaderChooses = false)
    {
        try
        {
            IEnumerable<ExtensionCandidate> candidates = ExtensionLoader.Discover(_extensionsDirectory).Candidates
                .Where(c => string.Equals(c.Manifest.Id, packId, StringComparison.Ordinal)
                    && (above is null || c.Manifest.Version > above)
                    && PackCompatibility.Check(c.Manifest, _host).IsCompatible)
                .OrderByDescending(c => c.Manifest.Version);
            foreach (ExtensionCandidate candidate in candidates)
            {
                if (!asTheLoaderChooses || RefusedCopy(candidate.Directory) is not { } refused)
                {
                    return candidate.Manifest.Version;
                }

                if (FailedToLoad(refused))
                {
                    return null;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Fetches every extension's feed as one queue item at user priority and computes each one's
    ///     <see cref="ExtensionUpdateState" />. Never throws: a feed that cannot be fetched or read is a state.
    /// </summary>
    public async Task<IReadOnlyList<ExtensionUpdateState>> CheckAsync(CancellationToken ct = default)
    {
        ExtensionUpdateState?[] found = new ExtensionUpdateState?[Statuses.Count];
        await QueueWork.RunJob(_queue, QueueJobKind.ExtensionUpdate, "Check for extension updates", Owner, async ctx =>
        {
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(ct, ctx.CancellationToken);
            for (int i = 0; i < Statuses.Count; i++)
            {
                found[i] = await CheckCore(Statuses[i], linked.Token).ConfigureAwait(false);
            }
        }, DemoJobPriority.UserRequested).ConfigureAwait(false);

        // A pack the item never reached (cancelled, or the queue dropped it) reads as unreachable.
        ExtensionUpdateState[] states = new ExtensionUpdateState[Statuses.Count];
        for (int i = 0; i < states.Length; i++)
        {
            states[i] = found[i] ?? Unreachable(Statuses[i], "the check did not finish", null);
        }

        Remember(states);
        return states;
    }

    /// <summary><see cref="CheckAsync(CancellationToken)" /> for one extension.</summary>
    public async Task<ExtensionUpdateState> CheckAsync(string packId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packId);
        PackStatus status = Statuses.FirstOrDefault(s => string.Equals(s.Pack.Id, packId, StringComparison.Ordinal))
            ?? throw new ArgumentException($"'{packId}' is not a declared extension.", nameof(packId));
        ExtensionUpdateState? state = null;
        string name = status.Manifest?.Name ?? status.Pack.Id;
        await QueueWork.RunJob(_queue, QueueJobKind.ExtensionUpdate, $"Check for updates: {name}", Owner, async ctx =>
        {
            using CancellationTokenSource linked =
                CancellationTokenSource.CreateLinkedTokenSource(ct, ctx.CancellationToken);
            state = await CheckCore(status, linked.Token).ConfigureAwait(false);
        }, DemoJobPriority.UserRequested).ConfigureAwait(false);

        state ??= Unreachable(status, "the check did not finish", null);
        Remember([state]);
        return state;
    }

    /// <summary>
    ///     Downloads <paramref name="entry" />'s zip and stages it, as one queue item at user priority, in this
    ///     order: the bytes to <c>.staging/&lt;id&gt;/&lt;version&gt;.zip.part</c>, bounded by the feed's size;
    ///     the size and sha256 against the feed; a bounded extraction into <c>.staging/&lt;id&gt;/&lt;version&gt;/</c>
    ///     that refuses any entry escaping it; the manifest at the root, naming this id and version and an
    ///     assembly that is present; the trust policy over the unpacked directory; then one rename to
    ///     <c>&lt;id&gt;/&lt;version&gt;/</c>. Any refusal removes the staging files. An already present target is
    ///     <see cref="StageOutcome.AlreadyInstalled" />, and nothing is changed.
    /// </summary>
    public async Task<StageResult> DownloadAndStageAsync(ExtensionFeedEntry entry,
        IProgress<ExtensionDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        StageResult? result = null;
        ITrustPolicy policy = TrustFor(entry);
        await QueueWork.RunJob(_queue, QueueJobKind.ExtensionUpdate,
            $"Download extension update: {entry.Manifest.Name} {entry.Version}", Owner,
            async ctx =>
            {
                using CancellationTokenSource linked =
                    CancellationTokenSource.CreateLinkedTokenSource(ct, ctx.CancellationToken);
                result = await StageLocked(entry, policy, ctx, progress, true, linked.Token).ConfigureAwait(false);
            }, DemoJobPriority.UserRequested).ConfigureAwait(false);

        return result ?? new StageResult(StageOutcome.Cancelled, null);
    }

    /// <summary>
    ///     The catalogue check, one queue item at user priority: for each first-party id this build can
    ///     install, does not ship and has no status for, the feed's highest offered version, what is already
    ///     on disk, and why a copy on disk did not load. Never throws; every feed failure is a status.
    /// </summary>
    public async Task<IReadOnlyList<InstallableExtension>> CheckCatalogueAsync(CancellationToken ct = default)
    {
        string[] ids = [.. _catalogue.Where(id => !IsShippedOrDeclared(id))];
        InstallableExtension?[] found = new InstallableExtension?[ids.Length];
        if (ids.Length > 0)
        {
            await QueueWork.RunJob(_queue, QueueJobKind.ExtensionUpdate, "Check for available extensions", Owner,
                async ctx =>
                {
                    using CancellationTokenSource linked =
                        CancellationTokenSource.CreateLinkedTokenSource(ct, ctx.CancellationToken);
                    for (int i = 0; i < ids.Length; i++)
                    {
                        found[i] = await CatalogueCore(ids[i], linked.Token).ConfigureAwait(false);
                    }
                }, DemoJobPriority.UserRequested).ConfigureAwait(false);
        }

        InstallableExtension[] entries = new InstallableExtension[ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            entries[i] = found[i] ?? new InstallableExtension(ids[i], FirstPartyCatalog.NameOf(ids[i]), null, null, null, null, null,
                InstallableStatus.FeedUnreachable, "the check did not finish", CheckedAt: DateTimeOffset.UtcNow);
        }

        lock (_sync)
        {
            _lastCatalogue = entries;
        }

        return entries;
    }

    /// <summary>
    ///     The launch-time automatic stage, one queue item at background priority: for each first-party
    ///     extension this process runs, the feed is checked and a newer offered version is staged for the
    ///     next start. Judged by the install policy alone, so nothing unverified is ever staged here; the
    ///     states are remembered as the Settings rows show them. An id marked for removal is skipped, and a
    ///     stage never clears the marker: only a user's Install or Update undoes a Remove.
    /// </summary>
    public async Task<IReadOnlyList<ExtensionUpdateState>> AutoStageAsync(CancellationToken ct = default) =>
        (await AutoStageCoreAsync(ct).ConfigureAwait(false)).States;

    // Asked is true when the queue item ran a check; the placeholders for an item never run do not count.
    private async Task<(IReadOnlyList<ExtensionUpdateState> States, bool Asked)> AutoStageCoreAsync(
        CancellationToken ct)
    {
        PackStatus[] firstParty = [.. Statuses.Where(s => IsFirstParty(s) && !IsMarkedForRemoval(s.Pack.Id))];
        ExtensionUpdateState?[] found = new ExtensionUpdateState?[firstParty.Length];
        if (firstParty.Length > 0)
        {
            await QueueWork.RunJob(_queue, QueueJobKind.ExtensionUpdate, "Update extensions", Owner, async ctx =>
            {
                using CancellationTokenSource linked =
                    CancellationTokenSource.CreateLinkedTokenSource(ct, ctx.CancellationToken);
                for (int i = 0; i < firstParty.Length; i++)
                {
                    ExtensionUpdateState state = await CheckCore(firstParty[i], linked.Token).ConfigureAwait(false);
                    // A version that failed to load here is not downloaded again only to fail again; a newer
                    // one, an app update or a user's Update stages it.
                    if (state.Status == ExtensionUpdateStatus.UpdateAvailable && state.Offered is { } offered
                        && !ExtensionStaging.FailedToLoadBefore(_extensionsDirectory, offered.Manifest.Id,
                            offered.Version, _host.AppVersion))
                    {
                        StageResult result = await StageLocked(offered, _installTrust, ctx, null, false,
                            linked.Token).ConfigureAwait(false);
                        if (result.Outcome is StageOutcome.Installed or StageOutcome.AlreadyInstalled)
                        {
                            state = state with
                            {
                                Status = ExtensionUpdateStatus.PendingRestart, Pending = offered.Version, Offered = null
                            };
                        }
                    }

                    found[i] = state;
                }
            }).ConfigureAwait(false);
        }

        bool asked = found.Any(s => s is not null);
        ExtensionUpdateState[] states = new ExtensionUpdateState[firstParty.Length];
        for (int i = 0; i < states.Length; i++)
        {
            states[i] = found[i] ?? Unreachable(firstParty[i], "the check did not finish", null);
        }

        Remember(states);
        return (states, asked);
    }

    /// <summary>
    ///     <see cref="AutoStageAsync" /> behind the launch rule: only when <paramref name="autoUpdate" />
    ///     ("Install extension updates automatically") and <paramref name="checkAutomatically" /> ("Check for
    ///     updates automatically") are both on and <see cref="IsCheckDue" /> holds for
    ///     <paramref name="lastCheckUtc" />. True when at least one feed was asked, which is when the caller
    ///     records the time; false leaves the record alone, so a launch with no first-party extension to check,
    ///     or whose queue item never ran, never postpones the Settings check that lists the catalogue.
    /// </summary>
    public async Task<bool> AutoStageAtLaunchAsync(bool autoUpdate, bool checkAutomatically,
        DateTimeOffset? lastCheckUtc, DateTimeOffset now, CancellationToken ct = default)
    {
        if (!autoUpdate || !checkAutomatically || !IsCheckDue(lastCheckUtc, now))
        {
            return false;
        }

        (_, bool asked) = await AutoStageCoreAsync(ct).ConfigureAwait(false);
        return asked;
    }

    /// <summary>
    ///     Marks an installed first-party extension for removal: the folder is deleted at the next start,
    ///     since a loaded assembly is locked on Windows, or at once when nothing of that id is loaded (a copy
    ///     refused after its assembly loaded counts as loaded). Only packId's folder is touched. Allowed
    ///     for a status whose source is <see cref="PackSource.Installed" /> and for a catalogue id with
    ///     folders on disk and no status; never for a shipped id. False when refused, or when nothing is on disk.
    /// </summary>
    public async Task<bool> RemoveInstalledAsync(string packId)
    {
        ArgumentNullException.ThrowIfNull(packId);
        PackStatus? status = Statuses.FirstOrDefault(s => string.Equals(s.Pack.Id, packId, StringComparison.Ordinal));
        bool allowed = status is { Source: PackSource.Installed }
            || (status is null && _catalogue.Contains(packId, StringComparer.Ordinal)
                && !_shippedIds.Contains(packId, StringComparer.Ordinal));
        string idFolder = Path.Combine(_extensionsDirectory, packId);
        if (!allowed || !ExtensionStaging.IsInside(_extensionsDirectory, idFolder) || !Directory.Exists(idFolder))
        {
            return false;
        }

        return await QueueWork.RunAsync(_queue, QueueJobKind.ExtensionUpdate, $"Remove extension: {packId}", Owner,
            () =>
            {
                try
                {
                    ExtensionStaging.MarkForRemoval(_extensionsDirectory, packId);
                    AppLog.ExtensionRemovalMarked(Log, packId);
                    if (!IsLoaded(packId))
                    {
                        ExtensionStaging.ApplyPendingRemoval(_extensionsDirectory, packId, Log);
                    }

                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.OperationFailed(Log, "mark an extension for removal", ex);
                    return false;
                }
            }, false, DemoJobPriority.UserRequested).ConfigureAwait(false);
    }

    /// <summary>
    ///     The start-of-run sweep, as a background queue item: removes <c>extensions/.staging/</c> whole (a
    ///     download that did not finish), then every staged version of a known extension that is not newer
    ///     than the running copy and is not the directory the running copy loaded from. Newer versions stay:
    ///     one the loader refused today may load after an app update. The exception is a staged update of a
    ///     shipped extension that failed to load this launch: the loader would choose it again at every start
    ///     and never look at an older staged copy, so it is deleted, at the next start when its assembly is
    ///     mapped. Touches nothing outside <c>extensions/</c> and never follows a link.
    /// </summary>
    // The sweep joins the stage chain: it is a background item and a user's Update a user item, which the queue
    // runs side by side, and deleting .staging under a stage in flight breaks that stage.
    public Task CleanupOnStartAsync() =>
        QueueWork.RunJob(_queue, QueueJobKind.ExtensionUpdate, "Tidy staged extension updates", Owner,
            _ => AfterStages(Cleanup));

    // Runs `sweep` once every stage queued before it has finished; a stage queued after waits for the sweep.
    private async Task AfterStages(Action sweep)
    {
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_stageSync)
        {
            previous = _stageTail;
            _stageTail = Task.WhenAll(previous, done.Task);
        }

        try
        {
            await previous.ConfigureAwait(false); // never faults: every link ends with SetResult
            sweep();
        }
        finally
        {
            done.SetResult();
        }
    }

    /// <summary>The sweep behind <see cref="CleanupOnStartAsync" />, inline. Never throws.</summary>
    public void Cleanup()
    {
        try
        {
            string staging = ExtensionStaging.StagingRoot(_extensionsDirectory);
            if (Directory.Exists(staging) && ExtensionStaging.IsInside(_extensionsDirectory, staging))
            {
                ExtensionStaging.DeleteTree(staging);
                AppLog.ExtensionStagingRemoved(Log, staging, "unfinished download");
            }

            if (!Directory.Exists(_extensionsDirectory))
            {
                return;
            }

            ExtensionLoader.Discovery discovery = ExtensionLoader.Discover(_extensionsDirectory);
            foreach (PackStatus status in Statuses)
            {
                if (status.Manifest is not { } running)
                {
                    continue;
                }

                string? runningDirectory = status.Source switch
                {
                    PackSource.Staged staged => Path.GetFullPath(staged.Directory),
                    PackSource.Installed installed => Path.GetFullPath(installed.Directory),
                    _ => null
                };
                foreach (ExtensionCandidate candidate in discovery.Candidates)
                {
                    if (!string.Equals(candidate.Manifest.Id, status.Pack.Id, StringComparison.Ordinal)
                        || candidate.Manifest.Version > running.Version)
                    {
                        continue;
                    }

                    string directory = Path.GetFullPath(candidate.Directory);
                    if (string.Equals(directory, runningDirectory, PathComparison)
                        || !ExtensionStaging.IsInside(_extensionsDirectory, directory))
                    {
                        continue;
                    }

                    ExtensionStaging.DeleteTree(directory);
                    string reason = "superseded by the running " + running.Version;
                    AppLog.ExtensionStagingRemoved(Log, directory, reason);
                }

                RemoveFailedCopies(status, running);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.OperationFailed(Log, "tidy staged extension updates", ex);
        }
    }

    // The staged copies of a shipped extension that the loader chose this launch and could not load. A
    // folder a stage has replaced since is not the copy that failed (RefusedCopy).
    private void RemoveFailedCopies(PackStatus status, ExtensionManifest running)
    {
        foreach (LoadOutcome outcome in status.Rejected)
        {
            if (!FailedToLoad(outcome) || (outcome.Version is { } version && version <= running.Version)
                || string.IsNullOrEmpty(outcome.Directory) || RefusedCopy(outcome.Directory) is null)
            {
                continue;
            }

            string directory = Path.GetFullPath(outcome.Directory);
            if (!ExtensionStaging.IsInside(_extensionsDirectory, directory) || !Directory.Exists(directory))
            {
                continue;
            }

            // Every such failure comes after the assembly loaded, and it stays mapped until this process
            // exits, so the folder is marked: the next start deletes it before anything loads.
            if (ExtensionStaging.MarkVersionForRemoval(_extensionsDirectory, directory))
            {
                AppLog.ExtensionStagingRemoved(Log, directory,
                    "it failed to load: " + outcome.Detail + "; deleted at the next start");
                // Discover lists a version only from a folder named after it.
                if ((outcome.Version ?? (SemVersion.TryParse(Path.GetFileName(directory), out SemVersion? named)
                        ? named
                        : null)) is { } failed)
                {
                    ExtensionStaging.RecordFailedLoad(_extensionsDirectory, status.Pack.Id, failed, _host.AppVersion);
                }
            }
        }
    }

    // A staged update of a shipped extension that ExtensionLoader.Select chose and Resolve then could not load.
    // Select chooses it again at the next start and falls back to the bundled copy without trying a lower one.
    private static bool FailedToLoad(LoadOutcome outcome) =>
        !outcome.External && outcome.Failure is LoadFailure.AssemblyLoadFailed or LoadFailure.EntryTypeMissing
            or LoadFailure.NotAPack or LoadFailure.IdentityMismatch or LoadFailure.ReferenceMismatch
            or LoadFailure.ProbeFailed;

    private async Task<ExtensionUpdateState> CheckCore(PackStatus status, CancellationToken ct)
    {
        string packId = status.Pack.Id;
        if (status.Manifest is not { } manifest)
        {
            return new ExtensionUpdateState(packId, packId, null, status.Source, ExtensionUpdateStatus.Unknown,
                Error: "the extension's own manifest could not be read", CheckedAt: DateTimeOffset.UtcNow);
        }

        Uri? url = TryResolveFeedUrl(packId, out string resolveDetail);
        if (url is null)
        {
            AppLog.ExtensionFeedCheckFailed(Log, packId, nameof(ExtensionUpdateStatus.FeedInvalid), resolveDetail);
            return new ExtensionUpdateState(packId, manifest.Name, manifest.Version, status.Source,
                ExtensionUpdateStatus.FeedInvalid,
                Error: FeedAddressError, LogDetail: resolveDetail, CheckedAt: DateTimeOffset.UtcNow);
        }

        string text;
        try
        {
            text = await _client.GetFeedAsync(url, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The rolling release does not exist until the first extension release creates it, so a 404 is
            // not a fault to show the user. It is not "up to date" either: a wrong feed address answers 404 too.
            AppLog.ExtensionFeedNotPublished(Log, packId, url);
            SemVersion? staged = PendingVersion(packId);
            return new ExtensionUpdateState(packId, manifest.Name, manifest.Version, status.Source,
                staged is null ? ExtensionUpdateStatus.NotPublished : ExtensionUpdateStatus.PendingRestart,
                Pending: staged,
                CheckedAt: DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.ExtensionFeedCheckFailed(Log, packId, nameof(ExtensionUpdateStatus.FeedUnreachable), ex.Message);
            return Unreachable(status, "the update feed could not be reached", ex.Message);
        }

        ExtensionFeed feed;
        try
        {
            feed = ExtensionFeed.Parse(text);
        }
        catch (ExtensionFeedException ex)
        {
            AppLog.ExtensionFeedCheckFailed(Log, packId, nameof(ExtensionUpdateStatus.FeedInvalid), ex.Message);
            return new ExtensionUpdateState(packId, manifest.Name, manifest.Version, status.Source,
                ExtensionUpdateStatus.FeedInvalid,
                Error: "the update feed could not be read", LogDetail: ex.Message, CheckedAt: DateTimeOffset.UtcNow);
        }

        if (!string.Equals(feed.Id, packId, StringComparison.Ordinal))
        {
            string detail = $"the feed is for '{feed.Id}'";
            AppLog.ExtensionFeedCheckFailed(Log, packId, nameof(ExtensionUpdateStatus.FeedInvalid), detail);
            return new ExtensionUpdateState(packId, manifest.Name, manifest.Version, status.Source,
                ExtensionUpdateStatus.FeedInvalid,
                Error: "the update feed is for another extension", LogDetail: detail, CheckedAt: DateTimeOffset.UtcNow);
        }

        SemVersion installed = manifest.Version;
        SemVersion? pending = PendingVersion(packId);
        ExtensionFeedEntry? latest = feed.Latest;
        ExtensionFeedEntry? offered = feed.Entries.FirstOrDefault(e => e.Version > installed && IsOfferedSafely(e));

        ExtensionUpdateStatus state;
        PackCompatibility? latestCompatibility = null;
        if (offered is not null && (pending is null || offered.Version > pending))
        {
            state = ExtensionUpdateStatus.UpdateAvailable;
        }
        else if (pending is not null)
        {
            state = ExtensionUpdateStatus.PendingRestart;
            offered = null;
        }
        else if (latest is not null && latest.Version > installed)
        {
            state = ExtensionUpdateStatus.NeedsNewerApp;
            latestCompatibility = PackCompatibility.Check(latest.Manifest, _host);
        }
        else
        {
            state = ExtensionUpdateStatus.UpToDate;
        }

        return new ExtensionUpdateState(packId, manifest.Name, installed, status.Source, state, offered, latest,
            latestCompatibility, pending,
            CheckedAt: DateTimeOffset.UtcNow);
    }

    // One catalogue entry: the feed, what is on disk, and why a copy on disk did not load. The feed's
    // failures become statuses; a copy on disk outranks the feed, since it is what the next start does.
    private async Task<InstallableExtension> CatalogueCore(string id, CancellationToken ct)
    {
        LoadOutcome? rejected = RejectedOnDisk(id);
        SemVersion? staged = HighestStaged(id, above: null);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string name = rejected?.Manifest?.Name ?? FirstPartyCatalog.NameOf(id);

        Uri? url = TryResolveFeedUrl(id, out string resolveDetail);
        ExtensionFeed? feed = null;
        InstallableStatus? feedStatus = null;
        string? error = null;
        string? logDetail = null;
        if (url is null)
        {
            AppLog.ExtensionFeedCheckFailed(Log, id, nameof(InstallableStatus.FeedInvalid), resolveDetail);
            feedStatus = InstallableStatus.FeedInvalid;
            error = FeedAddressError;
            logDetail = resolveDetail;
        }
        else
        {
            try
            {
                string text = await _client.GetFeedAsync(url, ct).ConfigureAwait(false);
                feed = ExtensionFeed.Parse(text);
                if (!string.Equals(feed.Id, id, StringComparison.Ordinal))
                {
                    feedStatus = InstallableStatus.FeedInvalid;
                    error = "the update feed is for another extension";
                    logDetail = $"the feed is for '{feed.Id}'";
                    feed = null;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                AppLog.ExtensionFeedNotPublished(Log, id, url);
                feedStatus = InstallableStatus.NotPublished;
            }
            catch (ExtensionFeedException ex)
            {
                AppLog.ExtensionFeedCheckFailed(Log, id, nameof(InstallableStatus.FeedInvalid), ex.Message);
                feedStatus = InstallableStatus.FeedInvalid;
                error = "the update feed could not be read";
                logDetail = ex.Message;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppLog.ExtensionFeedCheckFailed(Log, id, nameof(InstallableStatus.FeedUnreachable), ex.Message);
                feedStatus = InstallableStatus.FeedUnreachable;
                error = "the update feed could not be reached";
                logDetail = ex.Message;
            }
        }

        ExtensionFeedEntry? latest = feed?.Latest;
        ExtensionFeedEntry? offered = feed?.Entries.FirstOrDefault(IsOfferedSafely);
        name = offered?.Manifest.Name ?? latest?.Manifest.Name ?? name;
        PackCompatibility? latestCompatibility = null;
        InstallableStatus feedSide;
        if (feedStatus is { } failed)
        {
            feedSide = failed;
        }
        else if (offered is not null)
        {
            feedSide = InstallableStatus.Available;
        }
        else if (latest is not null)
        {
            feedSide = InstallableStatus.NeedsNewerApp;
            latestCompatibility = PackCompatibility.Check(latest.Manifest, _host);
        }
        else
        {
            feedSide = InstallableStatus.NotPublished;
        }

        lock (_sync)
        {
            _feedSide[id] = feedSide;
        }

        InstallableStatus status = Derive(rejected, staged, feedSide);
        return new InstallableExtension(id, name, offered, latest, latestCompatibility, staged, rejected, status,
            error, logDetail, now);
    }

    private const string FeedAddressError = "the update feed address could not be resolved";

    // A copy on disk outranks the feed, since it is what the next start does. A staged version above the
    // refused one is what the next start tries first.
    private static InstallableStatus Derive(LoadOutcome? rejected, SemVersion? staged, InstallableStatus feedSide)
    {
        if (staged is not null && (rejected?.Version is not { } refused || staged > refused))
        {
            return InstallableStatus.PendingRestart;
        }

        return rejected is not null ? InstallableStatus.NotLoaded : feedSide;
    }

    // The launch's refusal of a copy under extensions/<id>/ whose folder is still there. Matched by folder,
    // not by manifest id: Remove deletes extensions/<id>/, so a tree of this id under another id's folder is
    // that folder's problem and must not block Install here.
    private LoadOutcome? RejectedOnDisk(string id) =>
        _externalRejected.FirstOrDefault(o =>
            string.Equals(IdFolderOf(o.Directory), id, StringComparison.Ordinal) && Directory.Exists(o.Directory));

    // The launch's refusal of the copy in directory, from a declared pack's status or the external list. A
    // copy refused only for not being newer than the shipped one is not at fault, and a folder a stage has
    // replaced since no longer holds the copy the refusal was about.
    private LoadOutcome? RefusedCopy(string directory)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        lock (_sync)
        {
            if (_replaced.Contains(full))
            {
                return null;
            }
        }

        return Statuses.SelectMany(s => s.Rejected).Concat(_externalRejected)
            .FirstOrDefault(o => o.Failure is not LoadFailure.NotNewer
                && !string.IsNullOrEmpty(o.Directory)
                && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(o.Directory)), full,
                    PathComparison));
    }

    // directory is a copy the loader would consider: a discovered candidate the compatibility check accepts.
    private bool IsLoadableCopy(string directory)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        try
        {
            return ExtensionLoader.Discover(_extensionsDirectory).Candidates.Any(c =>
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(c.Directory)), full, PathComparison)
                && PackCompatibility.Check(c.Manifest, _host).IsCompatible);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable is not proof of damage: leave the folder alone.
            return true;
        }
    }

    // The resolver is caller-supplied; one that throws is a feed failure, never a failed queue item.
    private Uri? TryResolveFeedUrl(string packId, out string logDetail)
    {
        try
        {
            logDetail = string.Empty;
            return _feedUrl(packId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logDetail = ex.Message;
            return null;
        }
    }

    private string IdFolderOf(string path) => ExternalExtensions.IdFolderOf(_extensionsDirectory, path);

    // Code of packId is mapped in this process: a status, or a copy refused after its assembly loaded.
    private bool IsLoaded(string packId) =>
        Statuses.Any(s => string.Equals(s.Pack.Id, packId, StringComparison.Ordinal))
        || _externalRejected.Any(o => o.AssemblyLoaded
            && string.Equals(IdFolderOf(o.Directory), packId, StringComparison.Ordinal));

    // A shipped id, or one with a status this run: its own row covers it, so the catalogue never lists it.
    private bool IsShippedOrDeclared(string id) =>
        _shippedIds.Contains(id, StringComparer.Ordinal)
        || Statuses.Any(s => string.Equals(s.Pack.Id, id, StringComparison.Ordinal));

    // A declared first-party pack this process runs: the automatic stage's scope. A reserved id is never
    // a third-party copy, and the composition root leaves External statuses out of this service.
    private static bool IsFirstParty(PackStatus status) =>
        status.Pack.Id.StartsWith(ExternalExtensions.ReservedIdPrefix, StringComparison.Ordinal)
        && status.Manifest is not null;

    // A staged update of a shipped pack is judged by the policy the loader runs with; everything else
    // (a catalogue install, an update of an installed pack) by the signed-only install policy.
    private ITrustPolicy TrustFor(ExtensionFeedEntry entry)
    {
        PackStatus? status = Statuses.FirstOrDefault(s =>
            string.Equals(s.Pack.Id, entry.Manifest.Id, StringComparison.Ordinal));
        return status is { Source: PackSource.Shipped or PackSource.Staged } ? _trust : _installTrust;
    }

    private async Task<StageResult> StageLocked(ExtensionFeedEntry entry, ITrustPolicy policy, IQueueJobContext ctx,
        IProgress<ExtensionDownloadProgress>? progress, bool userInitiated, CancellationToken ct)
    {
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_stageSync)
        {
            previous = _stageTail;
            // A waiter cancelled early completes its own link, so the tail must still wait for the one before.
            _stageTail = Task.WhenAll(previous, done.Task);
        }

        try
        {
            try
            {
                // Never faults: every link ends with SetResult below.
                await previous.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Not StageCore's cancel path: that clears the staging paths the running stage may share.
                return new StageResult(StageOutcome.Cancelled, null);
            }

            return await StageCore(entry, policy, ctx, progress, userInitiated, ct).ConfigureAwait(false);
        }
        finally
        {
            done.SetResult();
        }
    }

    private void Remember(IEnumerable<ExtensionUpdateState> states)
    {
        lock (_sync)
        {
            foreach (ExtensionUpdateState state in states)
            {
                _last[state.PackId] = state;
            }
        }
    }

    // A predicate that throws offers nothing, the way a trust policy that throws trusts nothing.
    private bool IsOfferedSafely(ExtensionFeedEntry entry)
    {
        try
        {
            return IsOffered(entry, _host);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    private static ExtensionUpdateState Unreachable(PackStatus status, string error, string? logDetail) =>
        new(status.Pack.Id, status.Manifest?.Name ?? status.Pack.Id, status.Manifest?.Version, status.Source,
            ExtensionUpdateStatus.FeedUnreachable, Error: error, LogDetail: logDetail,
            CheckedAt: DateTimeOffset.UtcNow);

    // userInitiated: a click asked for this stage, so it undoes a pending Remove of the id. The automatic
    // stage never does, and gives way to a Remove pressed while it downloaded.
    private async Task<StageResult> StageCore(ExtensionFeedEntry entry, ITrustPolicy policy, IQueueJobContext ctx,
        IProgress<ExtensionDownloadProgress>? progress, bool userInitiated, CancellationToken ct)
    {
        string id = entry.Manifest.Id;
        SemVersion version = entry.Version;
        string name = entry.Manifest.Name;
        string installed = ExtensionStaging.InstalledPath(_extensionsDirectory, id, version);
        string part = ExtensionStaging.PartPath(_extensionsDirectory, id, version);
        string extracted = ExtensionStaging.ExtractPath(_extensionsDirectory, id, version);

        // The id was validated by the feed parser and the version is a SemVersion's own text, so these
        // cannot leave the tree; the check stands so a future caller cannot either.
        if (!ExtensionStaging.IsInside(_extensionsDirectory, installed)
            || !ExtensionStaging.IsInside(_extensionsDirectory, extracted))
        {
            return Refuse(entry, "the extension's id or version is not a valid folder name", null);
        }

        if (Directory.Exists(installed))
        {
            // A folder the next start would load is already the install. One this launch refused, or one that
            // is not a loadable copy of this version, is replaced, unless its assembly is mapped in this process.
            LoadOutcome? refused = RefusedCopy(installed);
            if (refused is null && IsLoadableCopy(installed))
            {
                return new StageResult(StageOutcome.AlreadyInstalled, installed);
            }

            if (refused is { AssemblyLoaded: true })
            {
                return Refuse(entry, refused.Detail, refused.LogDetail);
            }

            try
            {
                ExtensionStaging.DeleteTree(installed);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Refuse(entry, "the update could not be written to the app's data folder", ex.Message);
            }

            // DeleteTree leaves a file that will not delete, and the folder with it.
            if (Directory.Exists(installed))
            {
                return Refuse(entry, "the update could not be written to the app's data folder", null);
            }

            lock (_sync)
            {
                _replaced.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installed)));
            }
        }

        if (entry.Size > ExtensionStaging.MaxBytes)
        {
            return Refuse(entry, "the update is larger than the allowed size", null);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);
            ExtensionStaging.DeleteTree(extracted);
            File.Delete(part);

            long total = entry.Size;
            // Inline, not Progress<T>: that one posts through a synchronization context, and the caller's
            // own IProgress does its marshalling.
            InlineProgress bytes = new(received =>
            {
                progress?.Report(new ExtensionDownloadProgress(received, total));
                ctx.Report((int)Math.Min(100, received * 100 / Math.Max(1, total)), 100,
                    $"{Megabytes(received)} of {Megabytes(total)} MB");
            });
            await using (FileStream destination = new(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16,
                             useAsync: true))
            {
                await _client.DownloadAsync(entry.Url, destination, total, bytes, ct).ConfigureAwait(false);
            }

            if (ExtensionStaging.VerifyDownload(part, entry.Size, entry.Sha256) is { } mismatch)
            {
                return Refuse(entry, mismatch, null);
            }

            if (ExtensionStaging.Extract(part, extracted) is { } badArchive)
            {
                return Refuse(entry, badArchive, null);
            }

            ExtensionManifest? manifest =
                ExtensionStaging.ReadStagedManifest(extracted, id, version, out string? badManifest);
            if (manifest is null)
            {
                return Refuse(entry, badManifest!, null);
            }

            TrustVerdict verdict;
            try
            {
                verdict = policy.Judge(extracted, manifest);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                verdict = TrustVerdict.No("the trust check failed", ex.Message);
            }

            if (!verdict.Trusted)
            {
                return Refuse(entry, verdict.Reason ?? "the copy is not signed by this app's publisher",
                    verdict.LogDetail);
            }

            string marker = ExtensionStaging.RemovalMarkerPath(_extensionsDirectory, id);
            if (!userInitiated && File.Exists(marker))
            {
                RemoveStaging(part, extracted);
                return new StageResult(StageOutcome.Cancelled, null);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
            AfterRemovalCheck?.Invoke();
            // An install after Remove, before the restart, is a reinstall: the marker would sweep this copy. The
            // automatic stage found no marker above, so one here is a Remove pressed since, and it stands.
            if (userInitiated)
            {
                File.Delete(marker);
            }

            try
            {
                Directory.Move(extracted, installed);
            }
            catch (IOException) when (Directory.Exists(installed))
            {
                RemoveStaging(part, extracted);
                return new StageResult(StageOutcome.AlreadyInstalled, installed);
            }

            RemoveStaging(part, extracted);
            ExtensionStaging.ForgetFailedLoad(_extensionsDirectory, id);
            string versionText = version.ToString();
            AppLog.ExtensionUpdateStaged(Log, name, versionText, installed);
            return new StageResult(StageOutcome.Installed, installed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RemoveStaging(part, extracted);
            return new StageResult(StageOutcome.Cancelled, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException
                                       or ExtensionDownloadException
                                       or InvalidOperationException or OperationCanceledException)
        {
            string detail = ex is HttpRequestException or ExtensionDownloadException or OperationCanceledException
                ? "the download failed"
                : "the update could not be written to the app's data folder";
            return Refuse(entry, detail, ex.Message);
        }
    }

    private StageResult Refuse(ExtensionFeedEntry entry, string detail, string? logDetail)
    {
        RemoveStaging(ExtensionStaging.PartPath(_extensionsDirectory, entry.Manifest.Id, entry.Version),
            ExtensionStaging.ExtractPath(_extensionsDirectory, entry.Manifest.Id, entry.Version));
        string versionText = entry.Version.ToString();
        string suffix = logDetail is null ? string.Empty : " [" + logDetail + "]";
        AppLog.ExtensionUpdateRefused(Log, entry.Manifest.Name, versionText, detail, suffix);
        return new StageResult(StageOutcome.Refused, null, detail);
    }

    // Both staging paths, then the id folder under .staging when it is empty. Never the installed tree.
    private void RemoveStaging(string part, string extracted)
    {
        try
        {
            if (ExtensionStaging.IsInside(ExtensionStaging.StagingRoot(_extensionsDirectory), extracted))
            {
                ExtensionStaging.DeleteTree(extracted);
            }

            if (File.Exists(part)
                && ExtensionStaging.IsInside(ExtensionStaging.StagingRoot(_extensionsDirectory), part))
            {
                File.Delete(part);
            }

            string? idFolder = Path.GetDirectoryName(part);
            if (idFolder is not null && Directory.Exists(idFolder)
                && !Directory.EnumerateFileSystemEntries(idFolder).Any())
            {
                Directory.Delete(idFolder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The start-of-run sweep removes whatever this could not.
        }
    }

    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private static string Megabytes(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
}
