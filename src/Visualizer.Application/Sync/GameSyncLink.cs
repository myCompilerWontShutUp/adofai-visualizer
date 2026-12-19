using System.Diagnostics;
using System.Globalization;
using Visualizer.Application.Playback;
using static Visualizer.Core.Localization.ConsoleText;

namespace Visualizer.Application.Sync;

/// <summary>
/// One reading the game sent. <paramref name="PositionMs"/> is the input-calibrated song position: the clock the game
/// judges a press against, which is what falling notes are for. <paramref name="InputOffsetMs"/> and
/// <paramref name="VisualOffsetMs"/> are the player's own calibration in the game, kept only to show.
/// <paramref name="PitchRate"/> is the real playback rate, unlike the practice speed setting.
/// </summary>
/// <remarks>
/// <see cref="NoFail"/> is the game's No Fail, null when the mod did not say (an older one); <see cref="Judgments"/> its
/// judgment counts by HitMargin (TooEarly 0 … FailMiss 8, FailOverload 9), null likewise. Only link inspect reads them.
/// <see cref="Floor"/> is the highest tile reached since the level was loaded (scrController.currentFloorID never goes
/// down), so a restart leaves it on the tile the last run reached. <see cref="RestartFloor"/> is the tile a restart puts
/// the player on (GCS.checkpointNum: 0, a checkpoint's respawn tile, the practice start), null from an older mod.
/// <see cref="Difficulty"/> is the game's judgment difficulty (0 Lenient, 1 Normal, 2 Strict), null from an older mod.
/// <see cref="Ease"/> is the judgment ease the linker applies in the game now (1 for none), null from a linker without it.
/// <see cref="Hits"/> are the grades the game gave since the last line, each with its tile, null from a linker without them.
/// </remarks>
public sealed record GameSyncMessage(int Protocol, double ModClockMs, double PositionMs, string State, bool Paused,
    int Floor, double Speed, string Path, double PitchRate = 1, double InputOffsetMs = 0, double VisualOffsetMs = 0,
    bool Dead = false, bool? NoFail = null, IReadOnlyList<int>? Judgments = null, int? RestartFloor = null, int? Difficulty = null,
    double? Ease = null, IReadOnlyList<GameHitBatch>? Hits = null);

/// <summary>
/// The grades one game frame added, in the order the game gave them (HitMargin numbers, read by
/// <see cref="GameSyncLink.JudgmentNames"/>), with the player's tile before and after them. A counted grade moves the player
/// one tile on, so the last of them is the tile <paramref name="ToFloor"/>. <paramref name="DeviationMs"/> is how late the
/// game timed that newest press (negative is early), null when the frame moved no tile or the time was not a timing.
/// </summary>
public sealed record GameHitBatch(int FromFloor, int ToFloor, IReadOnlyList<int> Margins, double? DeviationMs);

/// <summary>
/// A tile the game moved onto, with the song position it was noticed at. The mod only looks once a frame, so the crossing
/// happened somewhere in the frame before this position: the reading is late by 0 to one frame, never early.
/// </summary>
public sealed record FloorCrossing(int Floor, double PositionMs);

/// <summary>
/// The times the game worked out for every tile of a level, in milliseconds, sent once when it loads. This is the game's
/// own schedule, so it settles the timing without watching the player move.
/// </summary>
public sealed record GameSyncLevel(string Path, IReadOnlyList<double> TimesMs);

/// <summary>What the link saw in one measurement window. Times are milliseconds unless the name says seconds.</summary>
public sealed record GameSyncReport(int Accepted, int Rejected, string? FirstRejection, double WindowSeconds,
    double IntervalMinMs, double IntervalMedianMs, double IntervalP95Ms, double IntervalMaxMs,
    double LatencyP95Ms, double LatencyMaxMs, double PositionRate,
    int LevelTiles, string? ModVersion, GameSyncMessage? Last, IReadOnlyList<string> Changes);

/// <summary>
/// Takes the readings the sync mod sends, checks them and measures the link: how often they arrive, how much the delay
/// varies and whether the song position advances with real time. Nothing here is persisted (AGENTS.md rule 5) and nothing
/// is sent back (<c>docs/game-sync-plan.md</c>).
/// </summary>
public sealed class GameSyncLink
{
    /// <summary>The message shape this app understands. A different one is refused instead of guessed at.</summary>
    public const int Protocol = 2;
    /// <summary>About half a minute of readings at the rate the mod sends them.</summary>
    private const int Capacity = 4000;
    /// <summary>How many state changes the report shows, newest last.</summary>
    private const int ChangeCapacity = 8;
    /// <summary>How many frames of grades wait for the app's frame at most; it takes them once a frame.</summary>
    private const int HitCapacity = 256;

    private sealed class OwnClock : IMonotonicClock
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        public double NowMs => _watch.Elapsed.TotalMilliseconds;
    }

    private readonly object _gate = new();
    private readonly IMonotonicClock _clock;
    private readonly double[] _intervals = new double[Capacity];
    private readonly double[] _latencies = new double[Capacity];
    /// <summary>How far apart two readings may be and still count as the song simply playing on.</summary>
    private const double MaxStepMs = 500;
    private readonly List<FloorCrossing> _crossings = [];
    private readonly List<string> _changes = [];
    private int _count;
    private int _next;
    private double _startedMs;
    private double _lastArrivedMs = double.NaN;
    private double _lastModMs = double.NaN;
    private double _lastPositionMs = double.NaN;
    private double _playedMs;
    private double _realMs;
    private int _accepted;
    private int _rejected;
    private string? _firstRejection;
    private GameSyncMessage? _last;
    private GameSyncLevel? _level;
    private string? _modVersion;
    private IReadOnlyList<string>? _judgmentNames;
    private bool _reportsHits;
    private readonly List<GameHitBatch> _hits = [];

    /// <summary>
    /// <paramref name="clock"/> should be the one the playback session runs on, so a reading's arrival can be compared
    /// with the playhead; without one the link keeps its own, which is enough for measuring the link alone.
    /// </summary>
    public GameSyncLink(IMonotonicClock? clock = null)
    {
        _clock = clock ?? new OwnClock();
        Reset();
    }

    /// <summary>Milliseconds since this link was made; the caller stamps arrivals with it.</summary>
    public double NowMs => _clock.NowMs;

    /// <summary>Whether anything has been accepted since the last reset.</summary>
    public bool HasReadings { get { lock (_gate) return _accepted > 0; } }

    /// <summary>The tiles the game has moved onto in the run it is playing now, oldest first.</summary>
    public IReadOnlyList<FloorCrossing> Crossings { get { lock (_gate) return _crossings.ToArray(); } }

    /// <summary>The newest reading and when it arrived, for following the game's clock.</summary>
    public (GameSyncMessage? Reading, double ArrivedMs) Latest
    {
        get { lock (_gate) return (_last, _lastArrivedMs); }
    }

    /// <summary>The build the connected mod came from, or null when it never said (an older mod, or none connected).</summary>
    public string? ModVersion { get { lock (_gate) return _modVersion; } }

    /// <summary>
    /// The names of the game's grades in the order of <see cref="GameSyncMessage.Judgments"/>, or null when the mod did not
    /// say (an older one). The game build of 2026-11-04 put new grades in the middle, so counts are read by these names.
    /// </summary>
    public IReadOnlyList<string>? JudgmentNames { get { lock (_gate) return _judgmentNames; } }

    /// <summary>Takes the grade names the mod sends with its version.</summary>
    public void SetJudgmentNames(IReadOnlyList<string>? names)
    {
        lock (_gate) _judgmentNames = names;
    }

    /// <summary>
    /// Whether the connected linker sends every grade with its tile (<see cref="GameSyncMessage.Hits"/>), as it says in its
    /// hello. An older one only sends counts, which the app can only pair with its own presses.
    /// </summary>
    public bool ReportsHits { get { lock (_gate) return _reportsHits; } }

    /// <summary>Takes what the mod's hello says about sending each grade with its tile.</summary>
    public void SetReportsHits(bool reports)
    {
        lock (_gate) _reportsHits = reports;
    }

    /// <summary>The grades that arrived since the last call, oldest first. The app's frame takes them once a frame.</summary>
    public IReadOnlyList<GameHitBatch> TakeHits()
    {
        lock (_gate)
        {
            if (_hits.Count == 0) return [];
            var taken = _hits.ToArray();
            _hits.Clear();
            return taken;
        }
    }

    /// <summary>Takes the mod's own version, which it sends first on every connection.</summary>
    public void SetMod(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        lock (_gate) _modVersion = version;
    }

    /// <summary>The tile times of the level the game is playing, or null until it has sent them.</summary>
    public GameSyncLevel? Level { get { lock (_gate) return _level; } }

    /// <summary>The level the game last reported, or null before anything arrived.</summary>
    public string? LevelPath { get { lock (_gate) return _last?.Path; } }

    /// <summary>The practice speed the game last reported; 1 when nothing has arrived.</summary>
    public double Speed { get { lock (_gate) return _last?.Speed ?? 1; } }

    /// <summary>Starts a new window: the samples, counts and state changes so far are dropped.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _count = 0;
            _next = 0;
            _accepted = 0;
            _rejected = 0;
            _firstRejection = null;
            _last = null;
            _lastArrivedMs = double.NaN;
            _lastModMs = double.NaN;
            _lastPositionMs = double.NaN;
            _changes.Clear();
            _crossings.Clear();
            _hits.Clear();
            // The level's tile times are reference data, not a measurement, so a new window keeps them.
            _playedMs = 0;
            _realMs = 0;
            _startedMs = NowMs;
        }
    }

    /// <summary>
    /// A mod connected. Its clock and its run start over with it (a restarted game counts from zero again), and it sends who
    /// it is and the level it has before anything else, so what the last connection said is dropped rather than mixed in.
    /// The measurement window stays: link -reset is what starts that over.
    /// </summary>
    public void BeginConnection()
    {
        lock (_gate)
        {
            if (_last is not null) Note(T("ModReconnected"));
            _last = null;
            _lastArrivedMs = double.NaN;
            _lastModMs = double.NaN;
            _lastPositionMs = double.NaN;
            _crossings.Clear();
            _level = null;
            _modVersion = null;
            _judgmentNames = null;
            _reportsHits = false;
            _hits.Clear();
        }
    }

    /// <summary>
    /// Checks one reading and takes it in. Returns null when it was accepted, otherwise why it was refused. Called from the
    /// thread that reads the pipe, so everything is under the lock.
    /// </summary>
    public string? Add(GameSyncMessage message, double arrivedMs)
    {
        ArgumentNullException.ThrowIfNull(message);
        var refusal = Check(message, arrivedMs);
        lock (_gate)
        {
            if (refusal != null)
            {
                _rejected++;
                _firstRejection ??= refusal;
                return refusal;
            }
            // The mod clock must not go backwards within a run; if it does, the reading is not from the run we are measuring.
            if (double.IsFinite(_lastModMs) && message.ModClockMs < _lastModMs)
            {
                _rejected++;
                _firstRejection ??= T("ModClockBack");
                return T("ModClockBack");
            }
            if (_last is { } previous && previous.State != message.State)
                Note($"{previous.State} -> {message.State} at {message.PositionMs.ToString("0", CultureInfo.InvariantCulture)} ms"
                     + (message.Paused ? " (paused)" : string.Empty));
            else if (_last is { } wasPaused && wasPaused.Paused != message.Paused)
                Note($"{(message.Paused ? "paused" : "resumed")} at {message.PositionMs.ToString("0", CultureInfo.InvariantCulture)} ms");

            // A new level, or the song put back to the start, ends the run: the tiles seen so far belong to the old one.
            if (_last is { } before && (before.Path != message.Path || message.PositionMs < _lastPositionMs - MaxStepMs))
            {
                _crossings.Clear();
                if (before.Path != message.Path && _level?.Path != message.Path) _level = null;
            }
            else if (_last is { } moved && message.Floor > moved.Floor && _crossings.Count < Capacity)
                _crossings.Add(new FloorCrossing(message.Floor, message.PositionMs));

            if (double.IsFinite(_lastArrivedMs) && arrivedMs > _lastArrivedMs)
            {
                var gap = arrivedMs - _lastArrivedMs;
                _intervals[_next] = gap;
                _latencies[_next] = arrivedMs - message.ModClockMs;
                _next = (_next + 1) % Capacity;
                if (_count < Capacity) _count++;
                // How fast the song position moves against real time, summed over the pairs where it simply played on.
                // A per-reading ratio is useless here: the game moves the position once a frame while the readings arrive
                // on their own, so single ratios swing wildly and only the totals mean anything.
                var step = message.PositionMs - _lastPositionMs;
                if (gap < MaxStepMs && step > 0 && step < MaxStepMs && !message.Paused && _last is { Paused: false })
                {
                    _playedMs += step;
                    _realMs += gap;
                }
            }
            // Every grade is a press to mark, so they pile up until the frame takes them; the newest reading alone would lose some.
            if (message.Hits is { Count: > 0 } hits)
                foreach (var hit in hits)
                    if (_hits.Count < HitCapacity) _hits.Add(hit);
            _accepted++;
            _last = message;
            _lastArrivedMs = arrivedMs;
            _lastModMs = message.ModClockMs;
            _lastPositionMs = message.PositionMs;
            return null;
        }
    }

    /// <summary>Takes the tile times of a level. A level is only ever sent once, so the newest one wins.</summary>
    public void SetLevel(GameSyncLevel level)
    {
        ArgumentNullException.ThrowIfNull(level);
        if (level.TimesMs.Any(time => !double.IsFinite(time))) { Refuse(T("TileTimeNaN")); return; }
        lock (_gate) _level = level;
    }

    /// <summary>Counts a line that could not be read as a reading at all, so the console can say the link is talking nonsense.</summary>
    public void Refuse(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_gate)
        {
            _rejected++;
            _firstRejection ??= reason;
        }
    }

    /// <summary>
    /// What the mod said it is. An older mod says nothing at all, which looks the same as one that sends no tile times,
    /// so that case is named instead of left to guess at.
    /// </summary>
    private static string ModLine(string? modVersion, string? appVersion) => modVersion is null
        ? T("ModOld")
        // Whole numbers: by its first characters a 1.1.1 linker would pass for 1.1.10's.
        : appVersion is not null && !string.Equals(appVersion, modVersion, StringComparison.Ordinal)
            ? T("ModMismatch", modVersion, appVersion)
            : T("ModLine", modVersion);

    private static string? Check(GameSyncMessage message, double arrivedMs)
    {
        if (message.Protocol != Protocol) return T("BadShape", message.Protocol, Protocol);
        if (!double.IsFinite(arrivedMs)) return T("BadArrival");
        if (!double.IsFinite(message.ModClockMs) || message.ModClockMs < 0) return T("BadModClock");
        if (!double.IsFinite(message.PositionMs)) return T("BadPosition");
        // The practice speed and the calibrations are only shown, so an odd value there never costs the position.
        if (message.Floor < -1) return T("BadFloor");
        if (string.IsNullOrWhiteSpace(message.State)) return T("BadState");
        if (string.IsNullOrWhiteSpace(message.Path)) return T("BadPath");
        return null;
    }

    private void Note(string change)
    {
        _changes.Add(change);
        if (_changes.Count > ChangeCapacity) _changes.RemoveAt(0);
    }

    /// <summary>The window as it stands. Null before anything was accepted or refused.</summary>
    public GameSyncReport? Report()
    {
        lock (_gate)
        {
            if (_accepted == 0 && _rejected == 0) return null;
            var intervals = Sorted(_intervals);
            var latencies = Sorted(_latencies);
            var middle = latencies.Length > 0 ? Percentile(latencies, 0.5) : 0;
            return new GameSyncReport(_accepted, _rejected, _firstRejection, (NowMs - _startedMs) / 1000,
                intervals.Length > 0 ? intervals[0] : 0,
                intervals.Length > 0 ? Percentile(intervals, 0.5) : 0,
                intervals.Length > 0 ? Percentile(intervals, 0.95) : 0,
                intervals.Length > 0 ? intervals[^1] : 0,
                latencies.Length > 0 ? Percentile(latencies, 0.95) - middle : 0,
                latencies.Length > 0 ? latencies[^1] - middle : 0,
                _realMs > 0 ? _playedMs / _realMs : 0,
                _level?.TimesMs.Count ?? 0, _modVersion, _last, _changes.ToArray());
        }
    }

    private double[] Sorted(double[] samples)
    {
        var taken = new double[_count];
        Array.Copy(samples, taken, _count);
        Array.Sort(taken);
        return taken;
    }

    private static double Percentile(double[] sorted, double part) =>
        sorted[Math.Clamp((int)Math.Round(part * (sorted.Length - 1)), 0, sorted.Length - 1)];

    /// <summary>The report as the console prints it, in the console's language.</summary>
    public static IReadOnlyList<string> Lines(GameSyncReport? report, bool listening, bool connected, string? problem,
        string? appVersion = null)
    {
        var lines = new List<string>();
        lines.Add(listening
            ? connected ? T("ListeningConnected") : T("ListeningWaiting")
            : T("NotListeningOpen"));
        if (problem != null) lines.Add(T("ProblemLine", problem));
        if (report is not { } r)
        {
            if (listening) lines.Add(T("NothingReceived"));
            return lines;
        }
        string Ms(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
        lines.Add(T("Readings", r.Accepted, r.Rejected, Ms(r.WindowSeconds))
                  + (r.FirstRejection is { } why ? T("FirstRefusal", why) : string.Empty));
        if (r.Accepted > 1)
        {
            lines.Add(T("LinkArrival", Ms(r.IntervalMinMs), Ms(r.IntervalMedianMs), Ms(r.IntervalP95Ms), Ms(r.IntervalMaxMs)));
            lines.Add(T("LinkDelay", Ms(r.LatencyP95Ms), Ms(r.LatencyMaxMs)));
            lines.Add(T("LinkPosition", r.PositionRate.ToString("0.000", CultureInfo.InvariantCulture)));
        }
        lines.Add(ModLine(r.ModVersion, appVersion));
        lines.Add(r.LevelTiles > 0 ? T("LevelTimes", r.LevelTiles) : T("LevelNoTimes"));
        if (r.Last is { } last)
        {
            lines.Add(T("GameLine", last.State + (last.Paused ? T("GamePaused") : string.Empty) + (last.Dead ? T("GameOver") : string.Empty),
                last.Floor, Ms(last.PositionMs), (last.PitchRate * 100).ToString("0", CultureInfo.InvariantCulture),
                (last.Speed * 100).ToString("0", CultureInfo.InvariantCulture)));
            lines.Add(T("OffsetsLine", Ms(last.InputOffsetMs), Ms(last.VisualOffsetMs)));
            lines.Add(T("PlayingLine", last.Path));
        }
        foreach (var change in r.Changes) lines.Add(T("ChangeLine", change));
        return lines;
    }
}
