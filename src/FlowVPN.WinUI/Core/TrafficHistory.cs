namespace FlowVPN;

internal readonly record struct TrafficPoint(DateTimeOffset At, double? Uploaded, double? Downloaded)
{
    public bool Available => Uploaded.HasValue && Downloaded.HasValue;
}

// Fixed-size history, synchronized by its owning timeline. Missing telemetry is a gap, never an invented zero.
internal sealed class TrafficHistory
{
    public const int Capacity = 900;
    readonly TrafficPoint[] points = new TrafficPoint[Capacity];
    int start, count;
    long sequence = -1;
    public string SessionId { get; private set; } = "";
    public string ProfileId { get; private set; } = "";
    public int Count => count;
    public bool Begin(string sessionId, string profileId)
    {
        if (SessionId == sessionId && ProfileId == profileId)
            return false;
        SessionId = sessionId;
        ProfileId = profileId;
        Array.Clear(points);
        start = count = 0;
        sequence = -1;
        return true;
    }
    public bool Add(long sampleSequence, DateTimeOffset at, double uploaded, double downloaded, bool breakBefore = false)
    {
        if (SessionId.Length == 0 || sampleSequence <= sequence || !double.IsFinite(uploaded) || !double.IsFinite(downloaded) || uploaded < 0 || downloaded < 0)
            return false;
        if (count > 0 && at <= Latest.At)
            return false;
        if (count > 0 && at - Latest.At > TimeSpan.FromTicks(1) && (breakBefore || sequence >= 0 && sampleSequence - sequence > 1))
            Gap(Latest.At.AddTicks(1));
        sequence = sampleSequence;
        Append(new(at, uploaded, downloaded));
        return true;
    }
    public bool Gap(DateTimeOffset at)
    {
        if (count == 0 || !Latest.Available || at <= Latest.At)
            return false;
        Append(new(at, null, null));
        return true;
    }
    TrafficPoint Latest => points[(start + count - 1) % Capacity];
    public void ResumeReplay(long nextSequence)
    {
        // A missed poll adds a provisional gap at receipt time. Replayed samples
        // carry the broker's timestamps and discontinuities, including older ones.
        if (count > 0 && !Latest.Available && nextSequence > sequence)
        {
            points[(start + count - 1) % Capacity] = default;
            count--;
        }
    }
    void Append(TrafficPoint point)
    {
        if (count == Capacity)
        {
            points[start] = point;
            start = (start + 1) % Capacity;
        }
        else
            points[(start + count++) % Capacity] = point;
    }
    public TrafficPoint[] Copy() => CopyFromRing(points, start, 0, count);

    public TrafficPoint[] Window(DateTimeOffset from, DateTimeOffset through) => Window(points, start, count, from, through);
    public static TrafficPoint[] Window(TrafficPoint[] frozen, DateTimeOffset from, DateTimeOffset through) =>
        Window(frozen, 0, frozen.Length, from, through);

    static TrafficPoint[] Window(TrafficPoint[] buffer, int origin, int count, DateTimeOffset from, DateTimeOffset through)
    {
        int first = Boundary(buffer, origin, count, from, afterEqual: false);
        int end = Boundary(buffer, origin, count, through, afterEqual: true);
        return end <= first ? [] : CopyFromRing(buffer, origin, first, end - first);
    }

    static TrafficPoint[] CopyFromRing(TrafficPoint[] buffer, int origin, int offset, int count)
    {
        if (count == 0)
            return [];
        int first = (origin + offset) % buffer.Length;
        int contiguous = Math.Min(count, buffer.Length - first);
        var copy = new TrafficPoint[count];
        Array.Copy(buffer, first, copy, 0, contiguous);
        Array.Copy(buffer, 0, copy, contiguous, count - contiguous);
        return copy;
    }

    static int Boundary(TrafficPoint[] buffer, int origin, int count, DateTimeOffset at, bool afterEqual)
    {
        int first = 0, end = count;
        while (first < end)
        {
            int middle = first + (end - first) / 2;
            var instant = buffer[(origin + middle) % buffer.Length].At;
            if (instant < at || (afterEqual && instant == at))
                first = middle + 1;
            else
                end = middle;
        }
        return first;
    }

    public static int Nearest(TrafficPoint[] visible, DateTimeOffset target)
    {
        if (visible.Length == 0)
            return -1;
        int right = Boundary(visible, 0, visible.Length, target, afterEqual: false);
        if (right == 0)
            return 0;
        if (right == visible.Length)
            return right - 1;
        return target - visible[right - 1].At <= visible[right].At - target ? right - 1 : right;
    }
    public void Prune(DateTimeOffset minimum)
    {
        while (count > 0 && points[start].At < minimum)
        {
            points[start] = default;
            start = (start + 1) % Capacity;
            count--;
        }
    }
    public void Clear()
    {
        Array.Clear(points);
        start = count = 0;
        sequence = -1;
        SessionId = ProfileId = "";
    }
    public static bool Continuous(TrafficPoint previous, TrafficPoint current) => previous.Available && current.Available &&
        current.At > previous.At && current.At - previous.At <= TimeSpan.FromMilliseconds(3000);
}

// The producer records every sample even while the UI dispatcher is busy or the window is hidden.
internal sealed class TrafficTimeline(TimeProvider? timeProvider = null)
{
    readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    readonly Lock gate = new();
    readonly TrafficHistory history = new();
    CoreTrafficSnapshot? latest;
    long receivedAt, anchorTick;
    DateTimeOffset anchorUtc;
    bool anchored;

    public CoreTrafficSnapshot? Latest
    {
        get
        {
            lock (gate)
                return latest;
        }
    }
    public int Count
    {
        get
        {
            lock (gate)
                return history.Count;
        }
    }
    public string SessionId
    {
        get
        {
            lock (gate)
                return history.SessionId;
        }
    }
    public DateTimeOffset Now
    {
        get
        {
            lock (gate)
                return NowAt(clock.GetTimestamp());
        }
    }

    DateTimeOffset NowAt(long tick) => anchored ? anchorUtc + clock.GetElapsedTime(anchorTick, tick) : clock.GetUtcNow();

    public bool Publish(CoreTrafficSnapshot? sample, string profileId, CancellationToken token)
    {
        lock (gate)
        {
            if (token.IsCancellationRequested || (sample == null && latest == null))
                return false;
            long tick = clock.GetTimestamp();
            sample ??= latest! with
            {
                HasSample = false,
                SampleAgeMilliseconds = long.MaxValue,
                TotalsAgeMilliseconds = AgeAt(latest!, totals: true, tick)
            };
            if (history.Begin(sample.SessionId, profileId))
                anchored = false;
            var frames = sample.Frames;
            latest = frames is null ? sample : sample with
            {
                Frames = null
            };
            receivedAt = tick;
            if (frames is { Length: > 0 })
            {
                history.ResumeReplay(frames[0].Sequence);
                foreach (var frame in frames)
                    history.Add(frame.Sequence, frame.At, frame.Uploaded, frame.Downloaded, frame.BreakBefore);
            }
            if (sample.HasSample && sample.SampleAgeMilliseconds is >= 0 and <= 3000 &&
                double.IsFinite(sample.UploadedPerSecond) && double.IsFinite(sample.DownloadedPerSecond) &&
                sample.UploadedPerSecond >= 0 && sample.DownloadedPerSecond >= 0)
            {
                if (!anchored)
                {
                    anchorUtc = sample.SampledAt.AddMilliseconds(sample.SampleAgeMilliseconds);
                    anchorTick = tick;
                    anchored = true;
                }
                if (frames is null)
                    history.Add(sample.Sequence, sample.SampledAt, sample.UploadedPerSecond, sample.DownloadedPerSecond);
            }
            else
                history.Gap(NowAt(tick));
            history.Prune(NowAt(tick).AddMinutes(-15));
            return true;
        }
    }

    public long Age(CoreTrafficSnapshot snapshot, bool totals)
    {
        lock (gate)
            return AgeAt(snapshot, totals, clock.GetTimestamp());
    }

    long AgeAt(CoreTrafficSnapshot snapshot, bool totals, long tick)
    {
        long age = totals ? snapshot.TotalsAgeMilliseconds : snapshot.SampleAgeMilliseconds;
        if (age < 0)
            return long.MaxValue;
        return ReferenceEquals(latest, snapshot)
            ? TrafficConnectionGroups.Sum(age, (long)clock.GetElapsedTime(receivedAt, tick).TotalMilliseconds)
            : age;
    }

    public TrafficPoint[] Copy()
    {
        lock (gate)
            return history.Copy();
    }
    public TrafficPoint[] Window(string sessionId, DateTimeOffset start, DateTimeOffset end)
    {
        lock (gate)
            return history.SessionId == sessionId ? history.Window(start, end) : [];
    }
    public void Clear()
    {
        lock (gate)
        {
            latest = null;
            anchored = false;
            history.Clear();
        }
    }
}

internal enum TrafficGrouping
{
    Application, Address
}
internal enum TrafficSort
{
    Total, Downloaded, Uploaded
}
internal sealed record TrafficConnectionGroup(string Key, string Name, string Detail, long Uploaded, long Downloaded, IReadOnlyList<CoreConnection> Connections);

internal static class TrafficConnectionGroups
{
    public static string Address(CoreConnection connection) => connection.Host.Length > 0 ? connection.Host :
        connection.DestinationIp.Length > 0 ? connection.DestinationIp : "Адрес не указан";
    public static string Application(CoreConnection connection)
    {
        if (connection.ProcessPath.Length == 0)
            return "Процесс не определён";
        string name = Path.GetFileNameWithoutExtension(connection.ProcessPath);
        return name.Length == 0 ? connection.ProcessPath : name;
    }
    public static long Sum(long left, long right)
    {
        left = Math.Max(0, left);
        right = Math.Max(0, right);
        return right > long.MaxValue - left ? long.MaxValue : left + right;
    }
    public static IReadOnlyList<TrafficConnectionGroup> Build(IReadOnlyList<CoreConnection> connections, TrafficGrouping grouping, TrafficSort sort, string search)
    {
        // A single term cannot cross a field boundary. Keep the original joined
        // search for phrases, including queries spanning multiple fields.
        bool phrase = search.Contains(' ');
        bool Matches(CoreConnection c) => phrase
            ? $"{c.Host} {c.DestinationIp} {c.ProcessPath} {c.Route}".Contains(search, StringComparison.OrdinalIgnoreCase)
            : c.Host.Contains(search, StringComparison.OrdinalIgnoreCase) ||
              c.DestinationIp.Contains(search, StringComparison.OrdinalIgnoreCase) ||
              c.ProcessPath.Contains(search, StringComparison.OrdinalIgnoreCase) ||
              c.Route.Contains(search, StringComparison.OrdinalIgnoreCase);
        var filtered = search.Length == 0 ? connections : connections.Where(Matches);
        var result = filtered.GroupBy(c => grouping == TrafficGrouping.Application ? c.ProcessPath : Address(c), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var rows = group.OrderByDescending(c => Sum(c.Uploaded, c.Downloaded)).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();
                return new TrafficConnectionGroup(group.Key, grouping == TrafficGrouping.Application ? Application(rows[0]) : Address(rows[0]),
                    grouping == TrafficGrouping.Application ? rows[0].ProcessPath : "", rows.Aggregate(0L, (n, c) => Sum(n, c.Uploaded)),
                    rows.Aggregate(0L, (n, c) => Sum(n, c.Downloaded)), rows);
            });
        return result.OrderByDescending(g => sort switch { TrafficSort.Downloaded => g.Downloaded, TrafficSort.Uploaded => g.Uploaded, _ => Sum(g.Uploaded, g.Downloaded) })
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
