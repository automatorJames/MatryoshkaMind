using System.Threading.Channels;
using MatryoshkaMind.Core;

namespace MatryoshkaMind.Library;

public enum IndexerState { Idle, Scanning, Indexing, Disabled }

/// <summary>
/// Keeps the library index in sync with the configured folders: incremental scans on startup,
/// on settings changes, and (debounced) whenever a watched folder changes.
/// </summary>
public sealed class LibraryIndexer : BackgroundService
{
    private readonly SettingsService _settings;
    private readonly LibraryIndex _index;
    private readonly ILogger<LibraryIndexer> _log;
    private readonly Channel<bool> _requests = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly List<FileSystemWatcher> _watchers = [];
    private Timer? _debounce;

    public LibraryIndexer(SettingsService settings, LibraryIndex index, ILogger<LibraryIndexer> log)
    {
        _settings = settings;
        _index = index;
        _log = log;
        _signature = Signature(settings.Current);
        _settings.Changed += s =>
        {
            var sig = Signature(s);
            if (sig == _signature) return; // only library-relevant changes trigger a rescan
            _signature = sig;
            ResetWatchers();
            RequestScan();
        };
    }

    private string _signature;

    private static string Signature(AppSettings s) => string.Join("|",
        s.LibraryEnabled, string.Join(";", s.LibraryDirectories), string.Join(";", s.FileExtensions), s.IncludePdf,
        string.Join(";", s.ExclusionPatterns), s.MaxFileSizeMb, s.LibraryModifiedAfter?.ToString("yyyy-MM-dd"));

    public IndexerState State { get; private set; } = IndexerState.Idle;
    public int Processed { get; private set; }
    public int ToProcess { get; private set; }
    public int Seen { get; private set; }
    public string? Current { get; private set; }
    public DateTime? LastCompleted { get; private set; }
    public List<string> RecentErrors { get; } = [];

    public event Action? Progress;

    public void RequestScan() => _requests.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        ResetWatchers();
        RequestScan();
        await foreach (var _ in _requests.Reader.ReadAllAsync(stop))
        {
            try
            {
                await ScanAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Library scan failed");
            }
            finally
            {
                if (State != IndexerState.Disabled) State = IndexerState.Idle;
                Current = null;
                Progress?.Invoke();
            }
        }
    }

    private async Task ScanAsync(CancellationToken stop)
    {
        var s = _settings.Current;
        if (!s.LibraryEnabled || s.LibraryDirectories.Count == 0)
        {
            State = IndexerState.Disabled;
            Progress?.Invoke();
            return;
        }

        State = IndexerState.Scanning;
        Processed = ToProcess = Seen = 0;
        RecentErrors.Clear();
        Progress?.Invoke();

        var exts = new HashSet<string>(s.FileExtensions.Select(NormalizeExt), StringComparer.OrdinalIgnoreCase);
        if (s.IncludePdf) exts.Add(".pdf");
        var excluder = new GlobMatcher(s.ExclusionPatterns);
        var maxBytes = (long)(s.MaxFileSizeMb * 1024 * 1024);
        var cutoff = s.LibraryModifiedAfter?.Date;
        var known = _index.Snapshot();
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var work = new List<(string path, string root, FileInfo fi)>();

        foreach (var root in s.LibraryDirectories.Where(Directory.Exists))
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
            foreach (var path in Directory.EnumerateFiles(root, "*", opts))
            {
                stop.ThrowIfCancellationRequested();
                if (!exts.Contains(Path.GetExtension(path))) continue;
                var rel = Path.GetRelativePath(root, path);
                if (excluder.IsExcluded(rel)) continue;
                FileInfo fi;
                try { fi = new FileInfo(path); } catch { continue; }
                if (fi.Length > maxBytes || fi.Name.StartsWith("~$")) continue; // Office lock files
                if (cutoff is { } c && fi.LastWriteTime < c) continue;          // older than the cutoff: dropped if indexed
                present.Add(path);
                Seen++;
                if (known.TryGetValue(path, out var k) && k.size == fi.Length && k.mtime == fi.LastWriteTimeUtc.Ticks) continue;
                work.Add((path, root, fi));
            }
        }

        var gone = known.Where(kv => !present.Contains(kv.Key)).Select(kv => kv.Value.id).ToList();
        if (gone.Count > 0) await _index.RemoveAsync(gone);

        State = IndexerState.Indexing;
        ToProcess = work.Count;
        Progress?.Invoke();

        var lastPing = DateTime.UtcNow;
        foreach (var (path, root, fi) in work.OrderByDescending(w => w.fi.LastWriteTimeUtc))
        {
            stop.ThrowIfCancellationRequested();
            Current = fi.Name;
            string? text = null, error = null;
            try
            {
                text = await Task.Run(() => TextExtractor.Extract(path), stop);
                if (text is null) error = "No extractable text";
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                if (RecentErrors.Count < 50) RecentErrors.Add($"{fi.Name}: {ex.Message}");
            }
            await _index.UpsertAsync(path, root, fi, text, error);
            Processed++;
            if ((DateTime.UtcNow - lastPing).TotalMilliseconds > 400)
            {
                lastPing = DateTime.UtcNow;
                Progress?.Invoke();
            }
        }

        if (work.Count > 0 || gone.Count > 0 || _index.TopCorpusTerms.Count == 0)
            await _index.RecomputeKeywordsAsync();
        LastCompleted = DateTime.Now;
    }

    private void ResetWatchers()
    {
        lock (_watchers)
        {
            foreach (var w in _watchers) w.Dispose();
            _watchers.Clear();
            foreach (var dir in _settings.Current.LibraryDirectories.Where(Directory.Exists))
            {
                try
                {
                    var w = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName,
                        InternalBufferSize = 64 * 1024,
                    };
                    w.Changed += OnFsEvent;
                    w.Created += OnFsEvent;
                    w.Deleted += OnFsEvent;
                    w.Renamed += OnFsEvent;
                    w.Error += (_, _) => RequestScanSoon();
                    w.EnableRaisingEvents = true;
                    _watchers.Add(w);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Can't watch {Dir}", dir);
                }
            }
        }
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => RequestScanSoon();

    private void RequestScanSoon()
    {
        _debounce?.Dispose();
        _debounce = new Timer(_ => RequestScan(), null, TimeSpan.FromSeconds(8), Timeout.InfiniteTimeSpan);
    }

    public static string NormalizeExt(string e)
    {
        e = e.Trim().ToLowerInvariant();
        return e.StartsWith('.') ? e : "." + e;
    }

    public override void Dispose()
    {
        lock (_watchers) foreach (var w in _watchers) w.Dispose();
        _debounce?.Dispose();
        base.Dispose();
    }
}
