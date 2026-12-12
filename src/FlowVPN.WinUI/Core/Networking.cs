using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace FlowVPN;

public record Uplink(string Name, string Dns)
{
    public string AdapterId { get; init; } = "";
    internal bool IsValid => !string.IsNullOrWhiteSpace(Name) && Name.Length <= 256 &&
        !string.IsNullOrWhiteSpace(AdapterId) && AdapterId.Length <= 256 &&
        IPAddress.TryParse(Dns, out var address) && address.AddressFamily == AddressFamily.InterNetwork;
}
public static class ConfigBuilder
{
    internal const string TunnelInterfaceName = "FlowVPN";
    internal static void CheckForConflictingTunnel()
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up)
                continue;
            bool usesOurInterface = adapter.Name.Equals(TunnelInterfaceName, StringComparison.OrdinalIgnoreCase);
            bool activeVpn = System.Text.RegularExpressions.Regex.IsMatch(adapter.Name + " " + adapter.Description,
                "TAP|DCO|OpenVPN|Outline|WireGuard", System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
                adapter.GetIPProperties().UnicastAddresses.Any(a => a.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal));
            if (usesOurInterface || activeVpn)
                throw new InvalidOperationException("Обнаружен другой активный VPN-адаптер. Отключите его перед подключением.");
        }
    }
    public static Uplink Detect()
    {
        // Windows orders GetAdaptersAddresses by route metric. Preserve that order
        // among eligible physical uplinks, including when Ethernet and Wi-Fi are both up.
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up ||
                n.NetworkInterfaceType is not (NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet) ||
                System.Text.RegularExpressions.Regex.IsMatch(n.Name + " " + n.Description, "TAP|TUN|DCO|VPN|Virtual|Hyper-V|VMware|WireGuard|Outline", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                continue;
            var ip = n.GetIPProperties();
            if (!ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                continue;
            string dns = ip.DnsAddresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString() ?? "1.1.1.1";
            return new(n.Name, dns)
            {
                AdapterId = n.Id
            };
        }
        throw new Exception("Не найдено физическое подключение с IPv4-шлюзом. Подключите Wi-Fi или Ethernet.");
    }
    public static async Task<JsonObject> Build(Settings settings, VpnProfile profile, Uplink link, int proxyPort, CoreControl? control = null, ProxyAccess? proxyAccess = null)
    {
        var plan = await BrokerPlanBuilder.Create(settings, profile);
        using var ownedControl = control is null ? new CoreControl(proxyPort) : null;
        return BrokerConfig.Build(plan, link, proxyPort, control ?? ownedControl!, proxyAccess ?? new ProxyAccess());
    }
}
public static class CoreCli
{
    public static Task<string> Run(params string[] args) => Run(CancellationToken.None, args);

    public static Task<string> Run(CancellationToken token, params string[] args) => RunCore(token, null, args);

    public static Task<string> Check(JsonObject configuration, CancellationToken token = default) => RunCore(token, configuration, "check", "-c", "stdin");

    static async Task<string> RunCore(CancellationToken token, JsonObject? configuration, params string[] args)
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = configuration != null,
            StandardInputEncoding = configuration == null ? null : new System.Text.UTF8Encoding(false),
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("--disable-color");
        foreach (var a in args)
            info.ArgumentList.Add(a);
        using var verifiedCore = await Task.Run(() => CoreIntegrity.Start(info), token).ConfigureAwait(false);
        var process = verifiedCore.Process;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            if (configuration != null)
            {
                // Serialize directly to the inherited pipe: connection secrets never need a temporary JSON file.
                await System.Text.Json.JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, configuration, cancellationToken: deadline.Token).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync(deadline.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            // Cancellation owns the child until it exits. In particular, the caller may
            // delete decompile fixtures only after this task has completed.
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            }
            catch (IOException) { }
            if (error is OperationCanceledException && !token.IsCancellationRequested)
                throw new TimeoutException("sing-box не завершил операцию за 25 секунд.", error);
            throw;
        }
        string result = (await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false));
        if (process.ExitCode != 0)
            throw new Exception(result.Trim());
        return result.Trim();
    }
}
public static class RuleRepository
{
    static readonly SemaphoreSlim UpdateGate = new(1, 1);
    internal static string CachePath => Path.Combine(Store.Rules, "ru-blocked.srs");
    const string AdmissionVersion = "geoip-broker-v1";
    public const string Repository = "https://github.com/runetfreedom/russia-blocked-geoip";
    const string Api = "https://api.github.com/repos/runetfreedom/russia-blocked-geoip/commits/release";
    public static string MetaPath => Path.Combine(Store.Rules, "metadata.json");
    public static JsonObject? Metadata()
    {
        try
        {
            using var stream = new FileStream(MetaPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return stream.Length is > 0 and <= 65536 ? JsonNode.Parse(stream)?.AsObject() : null;
        }
        catch { return null; }
    }
    public static string Description()
    {
        return Describe(Metadata());
    }
    public static string Describe(JsonObject? metadata)
    {
        if (metadata == null)
            return "База ещё не загружена";
        string revision = metadata["revision"]?.ToString() ?? "—";
        string date = DateTimeOffset.TryParse(metadata["fetched"]?.ToString(), out var fetched)
            ? fetched.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "неизвестно";
        return $"ru-blocked.srs  •  {metadata["bytes"]} байт\r\nЗагружено: {date}\r\nРевизия: {revision[..Math.Min(12, revision.Length)]}";
    }
    public static bool Due()
    {
        var m = Metadata();
        return !File.Exists(CachePath) || m == null ||
            !DateTimeOffset.TryParse(m["fetched"]?.ToString(), out var date) || !BaseRefreshSchedule.Fresh(date, DateTimeOffset.UtcNow);
    }
    internal static async Task<bool> ValidCache(JsonObject metadata, CancellationToken token = default)
    {
        try
        {
            await using var file = new FileStream(CachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, true);
            if (file.Length is <= 0 or > GeoIpRules.MaxBinaryBytes ||
                !Convert.ToHexString(await SHA256.HashDataAsync(file, token)).Equals(metadata["sha256"]?.ToString(), StringComparison.OrdinalIgnoreCase))
                return false;
            if (metadata["admission"]?.ToString() != AdmissionVersion)
            {
                // A matching legacy hash proves integrity, but older versions used different
                // acceptance limits. Validate the exact same open snapshot before reusing it.
                file.Position = 0;
                byte[] binary = GC.AllocateUninitializedArray<byte>((int)file.Length);
                await file.ReadExactlyAsync(binary, token);
                _ = await GeoIpRules.Prepare(binary, token);
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (InvalidDataException) { return false; }
    }
    public static async Task<bool> Update(HttpClient client, CancellationToken cancellationToken = default, IProgress<TransferProgress>? progress = null)
    {
        await UpdateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await UpdateCore(client, cancellationToken, progress).ConfigureAwait(false);
        }
        finally { UpdateGate.Release(); }
    }

    internal static async Task<bool> UpdateCore(HttpClient client, CancellationToken cancellationToken, IProgress<TransferProgress>? progress,
        int decodedLimit = GeoIpRules.MaxDecodedBytes)
    {
        GeoIpPublication.Recover(cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        if (!client.DefaultRequestHeaders.UserAgent.Any())
            client.DefaultRequestHeaders.UserAgent.ParseAdd(BoundedHttp.UserAgent);
        var commit = JsonNode.Parse(await BoundedHttp.DownloadRule(client, Api, 1024 * 1024, token, progress, "Версия IP-базы"));
        string revision = commit?["sha"]?.ToString() ?? throw new Exception("GitHub не вернул ревизию списка.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(revision, @"\A[0-9a-f]{40}\z"))
            throw new Exception("Некорректная ревизия GitHub.");
        var metadata = Metadata();
        progress?.Report(new("IP-база", TransferStage.Verifying));
        if (metadata?["revision"]?.ToString() == revision && await ValidCache(metadata, token))
        {
            metadata["fetched"] = DateTimeOffset.UtcNow.ToString("O");
            metadata["admission"] = AdmissionVersion;
            token.ThrowIfCancellationRequested();
            Store.WriteJson(MetaPath, metadata);
            return false;
        }
        string url = $"https://raw.githubusercontent.com/runetfreedom/russia-blocked-geoip/{revision}/srs/ru-blocked.srs";
        // The publisher provides detached SHA-256 for its DAT exports, but not for SRS.
        // Bind resumed bytes to the SRS blob in the immutable Git tree before admission.
        string treeUrl = $"https://api.github.com/repos/runetfreedom/russia-blocked-geoip/git/trees/{revision}:srs";
        var listing = JsonNode.Parse(await BoundedHttp.DownloadRule(client, treeUrl, 1024 * 1024, token, progress, "Идентификатор IP-базы"));
        if (listing?["truncated"]?.GetValue<bool>() != false || listing["tree"] is not JsonArray tree)
            throw new InvalidDataException("GitHub не вернул полное дерево IP-базы.");
        var blobs = tree.OfType<JsonObject>().Where(e => e["path"]?.GetValue<string>() == "ru-blocked.srs").Take(2).ToArray();
        if (blobs.Length != 1 || blobs[0]["type"]?.GetValue<string>() != "blob" || blobs[0]["mode"]?.GetValue<string>() != "100644" ||
            blobs[0]["size"] is not JsonValue size || !size.TryGetValue<int>(out int length) || length is <= 0 or > GeoIpRules.MaxBinaryBytes ||
            blobs[0]["sha"]?.GetValue<string>() is not { Length: 40 } blobId || !blobId.All(Uri.IsHexDigit))
            throw new InvalidDataException("Не удалось проверить идентификатор IP-базы.");
        var data = await ResumableDownload.GitBlob(client, url, blobId, length, Path.Combine(Store.Data, "downloads"), token, progress).ConfigureAwait(false);
        progress?.Report(new("IP-база", TransferStage.Verifying));
        _ = await GeoIpRules.Prepare(data, token, decodedLimit).ConfigureAwait(false);
        var next = new JsonObject
        {
            ["repository"] = Repository,
            ["url"] = url,
            ["revision"] = revision,
            ["fetched"] = DateTimeOffset.UtcNow.ToString("O"),
            ["bytes"] = data.Length,
            ["sha256"] = Convert.ToHexString(SHA256.HashData(data)),
            ["admission"] = AdmissionVersion
        };
        token.ThrowIfCancellationRequested();
        progress?.Report(new("IP-база", TransferStage.Applying));
        GeoIpPublication.Publish(data, next, token);
        return true;
    }
}
public sealed class VpnEngine : IDisposable
{
    internal CoreProxy? Proxy
    {
        get; private set;
    }
    public CoreSnapshot? Snapshot
    {
        get; private set;
    }
    internal string? RunningCoreVersion
    {
        get; private set;
    }
    public CoreTrafficSnapshot? Traffic => Timeline.Latest;
    public string ControlError { get; private set; } = "";
    public VpnHealth Health { get; private set; } = VpnHealth.Stopped;
    public bool Healthy => Running && Health == VpnHealth.Online;
    public bool Running => running && broker is { IsClosed: false };
    internal CancellationToken SessionToken => session?.Token ?? new CancellationToken(canceled: true);
    public bool Busy
    {
        get; private set;
    }
    public string Status => preparationStatus ?? status;
    string status = "Отключено";
    string? preparationStatus;
    public string? ActiveProfile
    {
        get; private set;
    }
    public string? ActiveProfileId
    {
        get; private set;
    }
    internal string? AppliedRoutingStamp
    {
        get; private set;
    }
    public int ProxyPort
    {
        get; private set;
    }
    public event Action? Changed;
    public event Action? TrafficChanged;
    readonly SemaphoreSlim refreshState = new(0, 1);
    TrafficPollSignal? trafficPoll;
    volatile bool windowHidden;
    volatile bool connectionDetailsNeeded;
    internal bool ConnectionDetailsNeeded
    {
        get => connectionDetailsNeeded;
        set
        {
            if (connectionDetailsNeeded == value)
                return;
            connectionDetailsNeeded = value;
            if (value && !WindowHidden && Running)
                RequestStateRefresh();
        }
    }

    // Visibility and view changes are serialized on the window dispatcher.
    void RequestStateRefresh()
    {
        if (refreshState.CurrentCount == 0)
            refreshState.Release();
    }

    internal bool WindowHidden
    {
        get => windowHidden;
        set
        {
            bool restored = windowHidden && !value;
            windowHidden = value;
            if (restored && Running)
            {
                RequestStateRefresh();
                _ = trafficPoll?.Request();
            }
        }
    }
    BrokerClient? broker;
    ModuleProcess? transportModule;
    CancellationTokenSource? session;
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim gate = new(1, 1), logGate = new(1, 1);
    internal TrafficTimeline Timeline { get; } = new();
    readonly EventHandler processExit;
    bool running, stopping;
    string? sessionFailure;
    int disposed;

    public VpnEngine()
    {
        processExit = (_, _) => Dispose();
        AppDomain.CurrentDomain.ProcessExit += processExit;
    }
    void Set(string message)
    {
        status = message;
        Changed?.Invoke();
    }
    public HttpClient Client()
    {
        var proxy = Proxy;
        if (!Running || proxy == null)
            throw new InvalidOperationException("Сначала подключите VPN, чтобы обновить список через него.");
        return BoundedHttp.Client(TimeSpan.FromSeconds(35), proxy);
    }

    internal static (Settings Settings, VpnProfile Profile) CaptureConnectionSettings(Settings settings, VpnProfile profile)
    {
        // The selected source may be refreshed in place while connecting. Detach only the inputs used by this launch.
        var source = settings.Sources.FirstOrDefault(item => item.Id == profile.SourceId);
        return (new Settings
        {
            BaseRulesEnabled = settings.BaseRulesEnabled,
            BaseDomainCategory = settings.BaseDomainCategory,
            AdditionalDomainCategories = [.. settings.AdditionalDomainCategories],
            AutoUpdateRules = settings.AutoUpdateRules,
            BaseUpdateTiming = settings.BaseUpdateTiming,
            Sources = source == null ? [] : [source.Copy()]
        }, profile.CopyForConnection());
    }

    public async Task<bool> Connect(Settings settings, VpnProfile profile, Func<string, CancellationToken, Task<bool>>? prepareModule = null,
        bool reconnect = false)
    {
        var originalSession = session;
        (settings, profile) = CaptureConnectionSettings(settings, profile);
        await gate.WaitAsync(lifetime.Token);
        bool keepOriginal = reconnect;
        ModuleProcess? candidate = null;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (reconnect != Running || reconnect && (originalSession == null || originalSession.IsCancellationRequested ||
                !ReferenceEquals(originalSession, session)))
                return false;
            Busy = true;
            if (!reconnect)
            {
                await StopInternal();
                Health = VpnHealth.Checking;
                session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                sessionFailure = null;
                Set("Подготовка подключения…");
            }
            else
                Changed?.Invoke();
            var token = session!.Token;
            BrokerClient.EnsureSupported();
            // On reconnect the current tunnel is expected. The broker repeats the
            // conflict and binary checks after confirming the old core's exit.
            if (!reconnect)
                ConfigBuilder.CheckForConflictingTunnel();
            var prepared = await PrepareTunnel(settings, profile, prepareModule, token);
            if (prepared == null)
            {
                if (!reconnect)
                    await StopInternal();
                return false;
            }
            var (plan, preparedModule) = prepared.Value;
            candidate = preparedModule;
            token.ThrowIfCancellationRequested();
            var current = reconnect ? broker! : new BrokerClient();
            broker = current;
            if (Volatile.Read(ref disposed) != 0)
            {
                current.Dispose();
                token.ThrowIfCancellationRequested();
            }

            void ActivateModule()
            {
                transportModule = candidate;
                candidate = null;
                if (transportModule is { } module)
                    _ = WatchModule(current, module, token);
            }
            BrokerState state;
            string? previousProfile = ActiveProfileId;
            var previousModule = transportModule;
            string[] finalLogs = [];
            try
            {
                if (reconnect)
                {
                    CancellationToken BeginReplacement()
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Running)
                            throw new InvalidOperationException("Активное подключение уже завершилось.");
                        keepOriginal = false;
                        session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                        token = session.Token;
                        originalSession!.Cancel();
                        originalSession.Dispose();
                        sessionFailure = null;
                        ResetTunnelState();
                        Health = VpnHealth.Checking;
                        ActivateModule();
                        Set("Переподключение…");
                        return token;
                    }
                    state = await current.Restart(plan, token, BeginReplacement, lines => finalLogs = lines);
                }
                else
                {
                    ActivateModule();
                    Set("Подтвердите разрешение Windows для VPN…");
                    state = await current.Start(plan, token);
                }
                token.ThrowIfCancellationRequested();
                if (!state.Running || state.ProcessId <= 0 || state.ProcessCreatedAt <= 0 || state.ProxyPort is < 1 or > 65535 || string.IsNullOrWhiteSpace(state.ProxyUsername) ||
                    state.ProxyUsername.Length > 128 || !BrokerWire.IsNonce(state.ProxyPassword) || state.AppliedUplink is not { IsValid: true })
                    throw new InvalidDataException("Процесс VPN не сообщил действующее подключение.");
                ActiveProfile = profile.Name;
                ActiveProfileId = profile.Id;
                AppliedRoutingStamp = AgentRoutingStamp.From(settings, profile);
                ProxyPort = state.ProxyPort;
                Proxy = new CoreProxy(state.ProxyPort, new NetworkCredential(state.ProxyUsername, state.ProxyPassword),
                    new CoreTcpPeer(state.ProcessId, state.ProcessCreatedAt));
                UpdateSnapshot(state);
                // Keep the new broker responsive even if flushing the old log or reaping its transport stalls.
                _ = WatchState(current, profile.Id, token);
                _ = WatchTraffic(current, profile.Id, token);
            }
            finally
            {
                if (!keepOriginal && previousModule != null)
                    await previousModule.DisposeAsync();
                if (finalLogs.Length != 0 && previousProfile != null)
                    await AppendLogs(previousProfile, finalLogs, CancellationToken.None);
            }
            if (state.Logs.Length != 0)
                await AppendLogs(profile.Id, state.Logs, token);
            token.ThrowIfCancellationRequested();
            Set("Проверка VPN-соединения…");
            using var client = Client();
            string? ip = null;
            for (int attempt = 0; attempt < 2 && Running; attempt++)
            {
                ip = await VpnConnectivity.Probe(client, token);
                if (ip != null)
                    break;
                await Task.Delay(1000, token);
            }
            token.ThrowIfCancellationRequested();
            if (ip == null || !Running)
                throw new InvalidOperationException("VPN не прошёл проверку соединения. Проверьте сервер, интернет и журнал профиля.");
            Health = VpnHealth.Online;
            Set("Подключено  •  " + ip);
            _ = WatchConnectivity(current, state.AppliedUplink, token);
            return true;
        }
        catch (OperationCanceledException) when (session?.IsCancellationRequested == true || lifetime.IsCancellationRequested)
        {
            string? failure = sessionFailure;
            await StopInternal();
            if (failure != null)
                throw new InvalidOperationException(failure);
            return false;
        }
        catch (System.ComponentModel.Win32Exception error) when (!reconnect && error.NativeErrorCode == 1223) { await StopInternal(); return false; }
        catch (BrokerRejectedException error)
        {
            if (error.State != null)
                await ApplyState(error.State, profile.Id, CancellationToken.None);
            await StopInternal();
            throw;
        }
        catch
        {
            if (!keepOriginal || !Running || session?.IsCancellationRequested == true)
                await StopInternal();
            throw;
        }
        finally
        {
            try
            {
                if (candidate != null)
                    await candidate.DisposeAsync();
            }
            finally { Busy = stopping; gate.Release(); Changed?.Invoke(); }
        }
    }

    async Task<(BrokerPlan Plan, ModuleProcess? Module)?> PrepareTunnel(Settings settings, VpnProfile profile,
        Func<string, CancellationToken, Task<bool>>? prepareModule, CancellationToken token)
    {
        void Report(string message)
        {
            preparationStatus = message;
            Changed?.Invoke();
        }
        ModuleProcess? module = null;
        try
        {
            if (settings.BaseRulesEnabled)
            {
                Report("Подготовка общей базы…");
                bool preparing = true;
                var progress = new Progress<TransferProgress>(value =>
                {
                    if (!preparing || token.IsCancellationRequested)
                        return;
                    string percent = value.TotalBytes is > 0 ? $" · {Math.Clamp(value.BytesReceived * 100d / value.TotalBytes.Value, 0, 100):0}%" : "";
                    Report("Подготовка общей базы: " + value.Item + percent);
                });
                try
                {
                    await BaseRulePreparation.Ensure(settings, token, progress);
                }
                finally { preparing = false; }
            }
            var selected = settings.Sources.FirstOrDefault(source => source.Id == profile.SourceId) ?? throw new InvalidOperationException("Выберите подключение.");
            if (selected.DynamicKey.Length > 0)
            {
                Report("Обновление динамического ключа Outline…");
                var updated = await Importers.DynamicOutline(selected.DynamicKey, token);
                selected.ConnectionJson = updated.ConnectionJson;
                selected.Transport = updated.Transport;
            }
            if (ModuleTransport.RequiredModule(selected) is not null)
            {
                Report("Подготовка модуля Outline…");
                if (prepareModule != null && !await prepareModule(ModuleTransport.OutlineCapability, token))
                {
                    token.ThrowIfCancellationRequested();
                    return null;
                }
                token.ThrowIfCancellationRequested();
                module = await ModuleProcess.StartAsync(selected, token);
            }
            var plan = await BrokerPlanBuilder.Create(settings, profile, token, module?.Transport);
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Store.ProfileLogs(profile.Id));
            if (module?.HasExited == true)
                throw new InvalidOperationException("Модуль Outline завершился до подключения.");
            return (plan, module);
        }
        catch
        {
            if (module != null)
                await module.DisposeAsync();
            throw;
        }
        finally { preparationStatus = null; }
    }

    void UpdateSnapshot(BrokerState state)
    {
        running = state.Running;
        Snapshot = state.Snapshot;
        RunningCoreVersion = state.Running ? state.Snapshot?.Version ?? RunningCoreVersion : null;
        ControlError = state.ControlError;
    }

    async Task ApplyState(BrokerState state, string profileId, CancellationToken token, bool notify = true)
    {
        UpdateSnapshot(state);
        if (state.Logs.Length > 0)
            await AppendLogs(profileId, state.Logs, token);
        if (notify && !token.IsCancellationRequested)
            Changed?.Invoke();
    }

    async Task AppendLogs(string profileId, string[] lines, CancellationToken token)
    {
        await logGate.WaitAsync(token);
        try
        {
            string path = Path.Combine(Store.ProfileLogs(profileId), "sing-box.log");
            if (File.Exists(path) && new FileInfo(path).Length > 5_000_000)
                File.Move(path, path + ".previous", true);
            string text = string.Join(Environment.NewLine, lines.Select(line => line.Length > 2000 ? line[..2000] : line)) + Environment.NewLine;
            await File.AppendAllTextAsync(path, text, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ControlError = "Не удалось записать журнал профиля";
        }
        finally { logGate.Release(); }
    }

    async Task WatchState(BrokerClient current, string profileId, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && ReferenceEquals(broker, current))
            {
                await refreshState.WaitAsync(TimeSpan.FromSeconds(4), token);
                bool visible = !WindowHidden;
                var state = await current.State(token, includeConnections: visible, totalsOnly: !ConnectionDetailsNeeded);
                if (token.IsCancellationRequested || !ReferenceEquals(broker, current))
                    return;
                // Routine hidden heartbeats still drain logs. Disconnects and health
                // transitions notify the tray through the normal lifetime paths.
                await ApplyState(state, profileId, token, notify: visible || !WindowHidden || !state.Running);
                if (!state.Running)
                {
                    await EndSession(current, token, "Соединение завершилось. Проверьте журнал.");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(broker, current))
            {
                if (error is BrokerRejectedException { State: { } state })
                    await ApplyState(state, profileId, CancellationToken.None);
                await EndSession(current, token, "Связь с процессом VPN потеряна: " + error.Message);
            }
        }
    }

    internal Task RefreshTrafficAsync(CancellationToken token) =>
        trafficPoll?.Request().WaitAsync(token) ?? Task.CompletedTask;

    async Task WatchTraffic(BrokerClient current, string profileId, CancellationToken token)
    {
        var poll = trafficPoll = new TrafficPollSignal();
        string? sessionId = null;
        long sequence = 0;
        try
        {
            while (!token.IsCancellationRequested && ReferenceEquals(broker, current))
            {
                var refresh = poll.BeginRead();
                try
                {
                    var sample = await current.Traffic(token, sessionId, sequence).ConfigureAwait(false);
                    if (token.IsCancellationRequested || !ReferenceEquals(broker, current))
                        return;
                    PublishTraffic(sample, profileId, token);
                    sessionId = sample.SessionId;
                    sequence = sample.Sequence;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or OperationCanceledException)
                {
                    if (token.IsCancellationRequested || !ReferenceEquals(broker, current))
                        return;
                    // Telemetry is optional. Health/lifecycle monitoring owns connection failures.
                    PublishTraffic(null, profileId, token);
                    if (current.IsClosed)
                        return;
                }
                finally { refresh?.TrySetResult(); }
                await poll.WaitAsync(WindowHidden, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            Interlocked.CompareExchange(ref trafficPoll, null, poll);
            poll.Stop();
        }
    }

    internal static bool FailSession(CancellationTokenSource? active, CancellationToken observed, string status, ref string? failure)
    {
        if (active == null || observed.IsCancellationRequested || active.Token != observed)
            return false;
        failure = status;
        active.Cancel();
        return true;
    }

    // Telemetry runs on the thread pool. An old response must never populate the new profile's chart.
    void PublishTraffic(CoreTrafficSnapshot? sample, string profileId, CancellationToken token)
    {
        if (Timeline.Publish(sample, profileId, token))
            TrafficChanged?.Invoke();
    }

    async Task EndSession(BrokerClient current, CancellationToken observed, string status)
    {
        // Writing the previous heartbeat's logs can finish after a new tunnel is established.
        var failed = session;
        if (!ReferenceEquals(broker, current) || !FailSession(failed, observed, status, ref sessionFailure))
            return;
        current.Dispose();
        await gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(broker, current) || !ReferenceEquals(session, failed))
                return;
            Busy = true;
            await StopInternal();
            Set(status);
        }
        finally { Busy = stopping; Changed?.Invoke(); gate.Release(); }
    }

    internal static async Task<Uplink?> ObserveUplink(Uplink applied, Func<Uplink> detect, CancellationToken token)
    {
        Uplink? Sample()
        {
            try
            {
                return detect();
            }
            catch (Exception) when (!token.IsCancellationRequested) { return null; }
        }

        var observed = await Task.Run(Sample, token).ConfigureAwait(false);
        if (observed == applied)
            return observed;
        // The adapter and its DNS can update separately during DHCP renewal.
        await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
        return await Task.Run(Sample, token).ConfigureAwait(false);
    }

    async Task WatchConnectivity(BrokerClient current, Uplink applied, CancellationToken token)
    {
        try
        {
            using var client = Client();
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), token);
                if (!ReferenceEquals(broker, current) || !Running)
                    return;
                var observed = await ObserveUplink(applied, ConfigBuilder.Detect, token);
                if (token.IsCancellationRequested || !ReferenceEquals(broker, current) || !Running)
                    return;
                bool same = observed == applied;
                string? ip = same ? await VpnConnectivity.Probe(client, token) : null;
                if (token.IsCancellationRequested || !ReferenceEquals(broker, current) || !Running)
                    return;
                Health = VpnConnectivity.Assess(observed != null, same, ip != null);
                Set(Health switch
                {
                    VpnHealth.NoNetwork => "Нет физического подключения к сети",
                    VpnHealth.NetworkChanged => "Сеть изменилась. Переподключите VPN",
                    VpnHealth.Unreachable => "Туннель не отвечает. Проверка повторится",
                    _ => "Подключено  •  " + ip
                });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(broker, current))
            {
                Health = VpnHealth.Unreachable;
                Set("Не удалось проверить туннель: " + error.Message);
            }
        }
    }

    public async Task CloseConnection(string id, CancellationToken token)
    {
        if (Busy || !Running)
            throw new InvalidOperationException("Дождитесь завершения операции с VPN.");
        var current = broker ?? throw new InvalidOperationException("Движок не запущен.");
        var active = SessionToken;
        var profile = ActiveProfileId;
        Task ApplyIfCurrent(BrokerState? state) =>
            state != null && !active.IsCancellationRequested && ReferenceEquals(broker, current) && profile != null && profile == ActiveProfileId
                ? ApplyState(state, profile, active)
                : Task.CompletedTask;
        try
        {
            var state = await current.CloseConnection(id, active, token);
            await ApplyIfCurrent(state);
        }
        catch (BrokerRejectedException error)
        {
            await ApplyIfCurrent(error.State);
            throw;
        }
    }

    void CancelSession()
    {
        try
        {
            session?.Cancel();
        }
        catch (ObjectDisposedException) { }
    }
    async Task StopInternal()
    {
        CancelSession();
        var old = broker;
        if (old != null)
        {
            stopping = true;
            Busy = true;
            Set("Отключение…");
            // An in-flight broker command can still be unwinding after IPC closes.
            // A timeout is not proof that its elevated child has actually stopped.
            try
            {
                await old.Stop(CancellationToken.None);
            }
            catch (Exception error) when (old.ExitConfirmed && error is (IOException or InvalidOperationException or OperationCanceledException or System.Text.Json.JsonException)) { }
            Interlocked.CompareExchange(ref broker, null, old);
        }
        var module = transportModule;
        if (module != null)
        {
            stopping = true;
            Busy = true;
            await module.DisposeAsync();
            Interlocked.CompareExchange(ref transportModule, null, module);
        }
        stopping = false;
        session?.Dispose();
        session = null;
        ResetTunnelState();
        Set("Отключено");
    }
    void ResetTunnelState()
    {
        running = false;
        ActiveProfile = null;
        ActiveProfileId = null;
        AppliedRoutingStamp = null;
        Proxy = null;
        ProxyPort = 0;
        Snapshot = null;
        RunningCoreVersion = null;
        Timeline.Clear();
        TrafficChanged?.Invoke();
        Health = VpnHealth.Stopped;
        ControlError = "";
    }
    public async Task Disconnect()
    {
        CancelSession();
        await gate.WaitAsync();
        try
        {
            Busy = true;
            Set("Отключение…");
            await StopInternal();
        }
        finally { Busy = stopping; Changed?.Invoke(); gate.Release(); }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        AppDomain.CurrentDomain.ProcessExit -= processExit;
        lifetime.Cancel();
        CancelSession();
        Interlocked.Exchange(ref broker, null)?.Dispose();
        Interlocked.Exchange(ref transportModule, null)?.Dispose();
        running = false;
        Proxy = null;
        Snapshot = null;
        RunningCoreVersion = null;
        Timeline.Clear();
    }

    async Task WatchModule(BrokerClient current, ModuleProcess module, CancellationToken token)
    {
        try
        {
            await module.WaitForExitAsync(token);
            if (!token.IsCancellationRequested && ReferenceEquals(transportModule, module))
                await EndSession(current, token, "Модуль Outline завершился. Подключение остановлено.");
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
    }
}
