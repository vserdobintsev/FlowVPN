using System.Text;
using System.Text.Json;

namespace FlowVPN;

internal static class CoreTrafficChecks
{
    public static async Task Run()
    {
        var passed = new List<string>();
        void Check(bool condition, string label)
        {
            if (!condition)
                throw new InvalidOperationException(label);
            passed.Add(label);
        }
        static CoreTrafficDelta Parse(string json) => CoreTrafficMonitor.ParseFrame(Encoding.UTF8.GetBytes(json));
        Check(Parse("{\"up\":123,\"down\":456}") == new CoreTrafficDelta(123, 456), "Traffic frame preserves byte counters");
        Check(Parse("{\"down\":0,\"up\":9223372036854775807}").Uploaded == long.MaxValue, "Traffic parser accepts the full nonnegative Int64 range without summation overflow");
        foreach (string invalid in new[]
        {
            "{}", "[]", "{\"up\":1}", "{\"up\":-1,\"down\":0}", "{\"up\":1.5,\"down\":0}",
            "{\"up\":9223372036854775808,\"down\":0}", "{\"up\":1,\"up\":2,\"down\":0}",
            "{\"up\":1,\"down\":0,\"extra\":3}", "{\"up\":\"1\",\"down\":0}", "{\"up\":null,\"down\":0}",
            "{\"up\":1,\"down\":0} trailing"
        })
        {
            bool rejected = false;
            try
            {
                _ = Parse(invalid);
            }
            catch (Exception error) when (error is InvalidDataException or JsonException) { rejected = true; }
            Check(rejected, "Traffic parser rejects malformed or ambiguous frame " + passed.Count);
        }

        var frames = new List<CoreTrafficDelta>();
        using (var fragmented = new FragmentedStream(Encoding.UTF8.GetBytes("{\"up\":1,\"down\":2}\n{\"up\":3,\"down\":4}\n")))
        {
            bool ended = false;
            try
            {
                await CoreTrafficMonitor.ReadFrames(fragmented, frames.Add, CancellationToken.None);
            }
            catch (EndOfStreamException) { ended = true; }
            Check(ended && frames.SequenceEqual(new[] { new CoreTrafficDelta(1, 2), new CoreTrafficDelta(3, 4) }), "Fragmented NDJSON frames parse independently and EOF is a stream gap");
        }
        using (var oversized = new MemoryStream(new byte[257]))
        {
            bool rejected = false;
            try
            {
                await CoreTrafficMonitor.ReadFrames(oversized, _ => { }, CancellationToken.None);
            }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "An unterminated traffic frame is bounded to 256 bytes");
        }
        using (var blocked = new WaitingStream())
        using (var cancellation = new CancellationTokenSource())
        {
            Task reading = CoreTrafficMonitor.ReadFrames(blocked, _ => { }, cancellation.Token);
            cancellation.Cancel();
            bool cancelled = false;
            try
            {
                await reading;
            }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "Traffic read cancellation owns and completes its pending read");
        }

        var clock = new ManualClock();
        var state = new CoreTrafficState(clock);
        string session = state.Snapshot().SessionId;
        Check(!state.Snapshot().HasSample && !state.Snapshot().HasTotals, "A fresh core session has no fabricated zero sample or total");
        state.BeginStream();
        clock.Advance(TimeSpan.FromSeconds(1));
        state.Record(new(1000, 2000));
        var sample = state.Snapshot();
        Check(sample.HasSample && sample.Sequence == 1 && sample.UploadedPerSecond == 1000 && sample.DownloadedPerSecond == 2000 && sample.SampleAgeMilliseconds == 0, "A one-second frame records rates and a unique sequence");
        state.RecordTotals(new("test", 15_000, 20_000, [], clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromSeconds(4));
        sample = state.Snapshot();
        Check(sample.SampleAgeMilliseconds == 4000 && sample.TotalsAgeMilliseconds == 4000 && sample.UploadedTotal == 15_000, "Sample and authoritative totals age independently using a monotonic clock");
        state.Record(new(10_000, 20_000));
        Check(!state.Snapshot().HasSample && state.Snapshot().Sequence == 1, "A delayed frame becomes a gap rather than an invented rate spike");
        state.Record(new(10_000, 20_000));
        Check(!state.Snapshot().HasSample, "A batched frame with near-zero arrival interval cannot create a rate spike");
        state.Disconnected();
        state.BeginStream();
        clock.Advance(TimeSpan.FromSeconds(1));
        state.Record(new(500, 700));
        sample = state.Snapshot();
        Check(sample.SessionId == session && sample.Sequence == 2 && sample.HasSample && sample.UploadedTotal == 15_000, "Stream reconnection keeps core identity and authoritative totals while resuming the sequence");
        state.RecordTotals(new("test", 0, 0, [], clock.GetUtcNow()));
        Check(state.Snapshot().UploadedTotal == 15_000 && state.Snapshot().DownloadedTotal == 20_000, "Regressing totals cannot overwrite the current core session counters");
        state.RecordTotals(new("test", long.MaxValue, long.MaxValue, [], clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromSeconds(1));
        state.Record(new(long.MaxValue, long.MaxValue));
        sample = state.Snapshot();
        Check(double.IsFinite(sample.UploadedPerSecond) && sample.UploadedTotal == long.MaxValue, "Large valid counters remain finite without adding stream deltas to totals");
        Check(new CoreTrafficState(clock).Snapshot().SessionId != session, "A new core session receives a new non-secret traffic identity");
        var timeline = new TrafficTimeline(clock);
        var first = sample;
        for (int i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            state.Record(new(i * 1000, 100));
            timeline.Publish(state.Snapshot(), "primary", CancellationToken.None);
        }
        var recorded = timeline.Copy();
        Check(recorded.Length == 5 && recorded[2].Uploaded == 2000, "A stalled UI consumer retains all five published samples including the middle peak");
        long initialAge = timeline.Age(timeline.Latest!, totals: true);
        var originalNow = timeline.Now;
        clock.WallOffset = TimeSpan.FromHours(1);
        clock.Advance(TimeSpan.FromSeconds(8));
        timeline.Publish(null, "primary", CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(2));
        Check(timeline.Age(timeline.Latest!, totals: true) == initialAge + 10000 &&
            timeline.Now == originalNow.AddSeconds(10), "Unavailable telemetry ages its previous totals across a wall-clock change");
        Check(!timeline.Publish(first, "obsolete", new(canceled: true)) && timeline.Count == 6 &&
            timeline.Window("obsolete", DateTimeOffset.MinValue, DateTimeOffset.MaxValue).Length == 0,
            "A cancelled publisher cannot replace history, and readers only receive their requested session");
        timeline.Clear();
        Check(timeline.Latest == null && timeline.Count == 0, "Stopping a session releases the last sample and its entire history");
        clock.WallOffset = TimeSpan.Zero;
        clock.Advance(TimeSpan.FromSeconds(1));
        state.BeginStream();
        clock.Advance(TimeSpan.FromSeconds(1));
        state.Record(new(1, 2));
        sample = state.Snapshot();
        var beforeClockChange = sample.SampledAt;
        clock.WallOffset = TimeSpan.FromHours(-1);
        clock.Advance(TimeSpan.FromSeconds(1));
        state.Record(new(1, 2));
        Check(state.Snapshot().SampledAt == beforeClockChange.AddSeconds(1), "Wall-clock changes cannot reorder traffic timestamps within a core session");
        foreach (int batch in new[] { 1, 2, 4, 119, 120 })
            ReplayChecks(Check, batch);
        await CheckPollSignal(Check);
        LogTailChecks(Check);

        var metadata = CoreControl.ParseSnapshot("{\"uploadTotal\":1,\"downloadTotal\":2,\"connections\":[{\"id\":\"" + Guid.NewGuid() + "\",\"metadata\":{\"destinationIP\":\"127.0.0.1\"}}]}", "test");
        Check(metadata.Connections.Single().DestinationIp == "127.0.0.1", "Connection snapshots preserve the destination address independently of hostname");
        Check(metadata.TotalConnectionCount == 1 && (metadata with
        {
            Connections = []
        }).TotalConnectionCount == 1, "IPC detail truncation preserves the authoritative active-connection count");
        var unicode = CoreControl.ParseSnapshot(
            """{"uploadTotal":1,"downloadTotal":2,"connections":[{"id":"00000000-0000-0000-0000-000000000001","metadata":{"host":"пример.рф","processPath":"Чат.exe"},"chains":["Прямой","Сеть"]}]}"""u8.ToArray(), "test");
        Check(unicode.Connections is [{ Host: "пример.рф", ProcessPath: "Чат.exe", Route: "Прямой → Сеть" }],
            "UTF-8 control responses preserve international hostnames, processes and route labels");
        var many = CoreControl.ParseSnapshot(JsonSerializer.SerializeToUtf8Bytes(new
        {
            uploadTotal = 1,
            downloadTotal = 2,
            connections = Enumerable.Range(0, 300).Select(_ => new { id = Guid.NewGuid(), metadata = new { host = new string('a', 400) } }).ToArray()
        }), "test");
        Check(many.TotalConnectionCount == 300 && many.Connections.Count == 256 && many.Connections.All(c => c.Host.Length == 253),
            "Connection parsing counts all valid identities while materializing at most 256 bounded detail records");
        foreach (string invalid in new[] { "{}", "{\"uploadTotal\":-1,\"downloadTotal\":0}", "{\"uploadTotal\":9223372036854775808,\"downloadTotal\":0}" })
        {
            bool rejected = false;
            try
            {
                _ = CoreControl.ParseSnapshot(Encoding.UTF8.GetBytes(invalid), "test");
            }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "Authoritative connection totals reject missing, negative or overflowing values " + passed.Count);
        }
        BrokerHost.ValidateRequest(new BrokerRequest { Command = "traffic" }, alreadyStarted: true);
        BrokerHost.ValidateRequest(new BrokerRequest { Command = "traffic", TrafficSession = session, AfterSequence = 1 }, alreadyStarted: true);
        foreach (var invalidCursor in new[]
        {
            new BrokerRequest { Command = "traffic", AfterSequence = -1 },
            new BrokerRequest { Command = "traffic", TrafficSession = "unknown", AfterSequence = 1 },
            new BrokerRequest { Command = "heartbeat", AfterSequence = 1 }
        })
        {
            bool rejected = false;
            try
            {
                BrokerHost.ValidateRequest(invalidCursor, alreadyStarted: true);
            }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "Broker rejects an invalid or misplaced traffic cursor " + passed.Count);
        }
        bool beforeStartRejected = false;
        try
        {
            BrokerHost.ValidateRequest(new BrokerRequest { Command = "traffic" }, alreadyStarted: false);
        }
        catch (InvalidDataException) { beforeStartRejected = true; }
        Check(beforeStartRejected, "Traffic IPC is read-only and only available after a core session starts");

        Store.Atomic(Path.Combine(Store.Data, "core-traffic-checks.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            Passed = passed.Count,
            Tests = passed,
            UsesTun = false,
            ExternalTraffic = false
        }, Store.JsonOptions));
    }

    static async Task CheckPollSignal(Action<bool, string> check)
    {
        var poll = new TrafficPollSignal();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var waiting = poll.WaitAsync(true, timeout.Token);
        var first = poll.Request();
        check(ReferenceEquals(first, poll.Request()), "Concurrent observer requests share one poll");
        await waiting;
        var reading = poll.BeginRead()!;
        var next = poll.Request();
        reading.SetResult();
        check(first.IsCompletedSuccessfully && !next.IsCompleted, "A request during an in-flight poll gets the next snapshot");
        await poll.WaitAsync(true, timeout.Token);
        poll.Stop();
        check(next.IsCompletedSuccessfully && poll.Request().IsCompleted, "Closing a session releases observers");
    }

    static void ReplayChecks(Action<bool, string> check, int batch)
    {
        var clock = new ManualClock();
        var state = new CoreTrafficState(clock);
        var timeline = new TrafficTimeline(clock);
        state.BeginStream();
        string? session = null;
        long sequence = 0;
        void Record(long upload)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            state.Record(new(upload, 1));
        }
        void Poll()
        {
            var snapshot = state.Snapshot(session, sequence);
            timeline.Publish(snapshot, "profile", CancellationToken.None);
            session = snapshot.SessionId;
            sequence = snapshot.Sequence;
        }

        for (int i = 1; i <= 900; i++)
        {
            Record(i == 25 ? 100_000 : 100);
            if (i % batch == 0)
                Poll();
        }
        Poll();
        var points = timeline.Copy();
        check(points.Length == 900 && points.All(p => p.Available) && points[24].Uploaded == 100_000,
            $"Polling every {batch} samples replays all 900 points including the peak");
        check(state.Snapshot(session, sequence).Frames is { Length: 0 }, "A repeated cursor returns no duplicate frames");
        Record(321);
        timeline.Publish(null, "profile", CancellationToken.None);
        Record(654);
        Poll();
        points = timeline.Copy();
        check(points[^2].Uploaded == 321 && points[^1].Uploaded == 654 && points.All(p => p.Available),
            "A transient poll error is repaired by the contiguous broker replay");

        state.Disconnected();
        state.BeginStream();
        Record(123);
        Poll();
        check(!timeline.Copy()[^2].Available, "A real stream discontinuity survives replay");
        for (int i = 0; i < CoreTrafficState.ReplayCapacity + 3; i++)
            Record(i);
        var overflow = state.Snapshot(session, sequence);
        check(overflow.Frames?.Length == CoreTrafficState.ReplayCapacity && overflow.Frames[0].Sequence == sequence + 4,
            "Lag beyond replay capacity returns only a bounded, ordered suffix");
        Poll();
        check(!timeline.Copy()[^(CoreTrafficState.ReplayCapacity + 1)].Available, "Missing sequence numbers leave an explicit chart gap");
        var replacement = new CoreTrafficState(clock);
        replacement.BeginStream();
        clock.Advance(TimeSpan.FromSeconds(1));
        replacement.Record(new(77, 88));
        var next = replacement.Snapshot(session, sequence);
        timeline.Publish(next, "other", CancellationToken.None);
        check(next.SessionId != session && next.Frames is [{ Sequence: 1 }] && timeline.Copy() is [{ Uploaded: 77 }],
            "A cursor from a previous core does not suppress or mix the replacement session");
    }

    static void LogTailChecks(Action<bool, string> check)
    {
        string path = Path.Combine(Store.Data, $"tail-{Guid.NewGuid():N}.log");
        var cache = new LogTail(3);
        try
        {
            File.WriteAllText(path, new string('ю', 60_000) + "\nпервая\nвторая\n", new UTF8Encoding(false));
            check(cache.Refresh(path, false) && cache.Text == "первая\nвторая\n", "A byte-limited UTF-8 tail begins at a whole line");
            var original = cache.Text;
            check(!cache.Refresh(path, false) && ReferenceEquals(cache.Text, original), "Unchanged logs reuse their display text");
            File.WriteAllText(path, "old\n" + new string('a', 99_995) + "\nend\n", new UTF8Encoding(false));
            check(cache.Refresh(path, false) && cache.Text.Length == 100_000 && cache.Text[0] == 'a',
                "A whole line beginning exactly at the byte budget is preserved");
            File.WriteAllText(path, "short");
            check(cache.Refresh(path, false) && cache.Text == "short", "Truncated logs replace the previous text");
            File.WriteAllText(path + ".new", "other");
            File.SetLastWriteTimeUtc(path + ".new", File.GetLastWriteTimeUtc(path));
            File.Move(path + ".new", path, true);
            check(cache.Refresh(path, false) && cache.Text == "other", "Equal-length rotated files with the same write time are distinguished");
            File.WriteAllBytes(path, [(byte)'A', 0xD1]);
            check(cache.Refresh(path, false) && cache.Text == "A", "An unfinished UTF-8 character is deferred");
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write))
                stream.WriteByte(0x8F);
            check(cache.Refresh(path, false) && cache.Text == "Aя", "Completing a character refreshes the tail");
            File.Delete(path);
            check(cache.Refresh(path, false) && !cache.Exists && cache.Text.Length == 0, "Deleting a log clears its cached text");
        }
        finally { File.Delete(path); File.Delete(path + ".new"); }
    }

    sealed class ManualClock : TimeProvider
    {
        long ticks;
        public TimeSpan WallOffset
        {
            get; set;
        }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks) + WallOffset;
        public void Advance(TimeSpan value) => ticks += value.Ticks;
    }
    sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], token);
    }
    sealed class WaitingStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }
}
