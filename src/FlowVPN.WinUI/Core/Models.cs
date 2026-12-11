using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FlowVPN;

public sealed class VpnSource
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "OpenVPN";
    public string DynamicKey { get; set; } = "";
    public string ConnectionJson { get; set; } = "{}";
    public ModuleTransportDescriptor? Transport
    {
        get; set;
    }
    public string Origin { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    internal VpnSource Copy() => (VpnSource)MemberwiseClone();
    public override string ToString() => $"{Name}  ·  {Kind}";
}
public sealed class AppRule
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Pattern { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string IconPath { get; set; } = "";
    public string ComponentRole { get; set; } = "application";
    public string ScopeNote { get; set; } = "";
    public override string ToString() => Name;
    // All fields are immutable strings; each profile owns a separate mutable rule object.
    public AppRule Copy() => (AppRule)MemberwiseClone();
    public static AppRule File(string path) => File(path, null);
    public static AppRule File(string path, string? name) => new() { Name = name ?? System.IO.Path.GetFileNameWithoutExtension(path), Path = path, Pattern = "(?i)^" + Regex.Escape(path) + "$" };
    public static AppRule Folder(string path, string? name = null) => new() { Name = name ?? System.IO.Path.GetFileName(path), Path = path, Pattern = "(?i)^" + Regex.Escape(path.TrimEnd('\\') + "\\") + @".*\.exe$" };
}
public sealed class VpnProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Новый профиль";
    public string SourceId { get; set; } = "";
    public string Mode { get; set; } = "include";
    public string Icon { get; set; } = "auto";
    public int IconColor { get; set; } = -1;
    public List<AppRule> Apps { get; set; } = [];
    public List<string> Domains { get; set; } = [];

    internal VpnProfile CopyForConnection()
    {
        var copy = (VpnProfile)MemberwiseClone();
        copy.Apps = Apps.ConvertAll(rule => rule.Copy());
        copy.Domains = [.. Domains];
        return copy;
    }

    public override string ToString() => Name;
}
public enum AgentPermissionMode
{
    Ask, Read, Full
}

public sealed class Settings
{
    public bool AgentEnabled
    {
        get; set;
    }
    public AgentPermissionMode AgentPermissions { get; set; } = AgentPermissionMode.Ask;
    public bool ConfirmAgentHistoryTransfer { get; set; } = true;
    public bool? AgentPaneOpen
    {
        get; set;
    }
    public bool AgentPaneCompact
    {
        get; set;
    }
    public double? AgentPaneWidth
    {
        get; set;
    }
    public string AgentHostId { get; set; } = "";
    public UpdatePreferences Updates { get; set; } = new();
    public int Version { get; set; } = 1;
    public string BaseDomainCategory { get; set; } = "ru-blocked";
    public List<string> AdditionalDomainCategories { get; set; } = [];
    public bool BaseRulesEnabled { get; set; } = true;
    public bool AutoUpdateRules { get; set; } = true;
    public BaseUpdateTiming BaseUpdateTiming { get; set; } = BaseUpdateTiming.AfterConnection;
    public bool StartInTray { get; set; } = true;
    public int Appearance { get; set; } = 0;
    public string SelectedProfileId { get; set; } = "";
    public bool ProfileOnboardingCompleted
    {
        get; set;
    }
    public List<ApplicationSet> ApplicationSets { get; set; } = [];
    public List<VpnSource> Sources { get; set; } = [];
    public List<VpnProfile> Profiles { get; set; } = [];
}
public sealed class ApplicationSet
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "network";
    public List<string> PresetIds { get; set; } = [];
}
public sealed class UpdatePreferences
{
    public string Channel { get; set; } = "stable";
    public bool CheckWhileOpen { get; set; } = true;
    public DateTimeOffset? LastCheckedUtc
    {
        get; set;
    }
    public string LastCheckedChannel { get; set; } = "";
    public string PendingVersion { get; set; } = "";
}
public static class Store
{
#if FLOWVPN_PACKAGE
    public static string Root => AppContext.BaseDirectory;
#else
    public static string Root = AppContext.BaseDirectory;
#endif
    public static string? DataDirectory;
    public static string Data => DataDirectory ?? System.IO.Path.Combine(Root, "data");
    public static string CoreDirectory => System.IO.Path.Combine(AppContext.BaseDirectory, "core");
    public static string Bin => System.IO.Path.Combine(CoreDirectory, "sing-box.exe");
    public static string Rules => System.IO.Path.Combine(Data, "rules");
    public static string Run => System.IO.Path.Combine(Data, "run");
    internal static string SettingsPath => System.IO.Path.Combine(Data, "settings", "settings.dat");
    public static string ProfileLogs(string id) => System.IO.Path.Combine(Data, "logs", "profiles", Hash(id));
    public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public static void Init()
    {
        Directory.CreateDirectory(Data);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!;
        acl.SetOwner(sid);
        foreach (var s in new[] { sid, new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") })
            acl.AddAccessRule(new FileSystemAccessRule(s, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Data).SetAccessControl(acl);
        // The module lease pins Data against renames while a tunnel is active.
        // Give settings a writable immediate parent outside that directory chain.
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsPath)!);
        string previous = System.IO.Path.Combine(Data, "settings.dat");
        if (File.Exists(previous) && !File.Exists(SettingsPath))
        {
            try
            {
                File.Move(previous, SettingsPath);
            }
            catch (IOException) when (File.Exists(SettingsPath)) { } // Concurrent initialization.
        }
        Directory.CreateDirectory(Rules);
        Directory.CreateDirectory(Run);
        Directory.CreateDirectory(System.IO.Path.Combine(Data, "logs"));
    }
    public static Settings Load()
    {
        Settings settings = new();
        try
        {
            using var stream = OpenSettings();
            byte[] bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            settings = JsonSerializer.Deserialize<Settings>(Native.Unprotect(bytes))
                ?? throw new InvalidDataException("Не удалось прочитать настройки.");
        }
        catch (FileNotFoundException) { }
        if (!Enum.IsDefined(settings.BaseUpdateTiming))
            settings.BaseUpdateTiming = BaseUpdateTiming.AfterConnection;
        BaseDomainSelection.From(settings).ApplyTo(settings);
        return settings;
    }
    internal static FileStream OpenSettings() => new(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    public static void Save(Settings s) => Atomic(SettingsPath, Native.Protect(JsonSerializer.SerializeToUtf8Bytes(s, JsonOptions)));
    internal static void SaveDomains(Settings settings, VpnProfile profile, List<string> domains)
    {
        var original = profile.Domains;
        profile.Domains = domains;
        try
        {
            Save(settings);
        }
        catch { profile.Domains = original; throw; }
    }
    public static void Atomic(string path, byte[] bytes)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            try
            {
                File.Move(tmp, path, true);
            }
            catch (UnauthorizedAccessException) when (File.Exists(path))
            {
                // MoveFileEx denies replacing an open destination even when its reader shares delete.
                // ReplaceFile can publish a new snapshot while that reader finishes the previous one.
                File.Replace(tmp, path, null);
            }
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
    public static void WriteJson(string path, JsonNode o) => Atomic(path, Encoding.UTF8.GetBytes(o.ToJsonString(JsonOptions)));
    public static string Hash(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static bool SameSource(VpnSource left, VpnSource right)
    {
        if (!string.Equals(left.Kind, right.Kind, StringComparison.Ordinal))
            return false;
        string? leftKey = left.DynamicKey?.Trim(), rightKey = right.DynamicKey?.Trim();
        if (!string.IsNullOrEmpty(leftKey) || !string.IsNullOrEmpty(rightKey))
            return !string.IsNullOrEmpty(leftKey) && string.Equals(leftKey, rightKey, StringComparison.Ordinal);
        return Equals(left.Transport, right.Transport) &&
            ((!string.IsNullOrEmpty(left.Fingerprint) && string.Equals(left.Fingerprint, right.Fingerprint, StringComparison.Ordinal)) ||
            string.Equals(left.ConnectionJson, right.ConnectionJson, StringComparison.Ordinal));
    }
    public static bool AddSource(Settings s, VpnSource source)
    {
        if (s.Sources.Any(x => SameSource(x, source)))
            return false;
        s.Sources.Add(source);
        return true;
    }
    public static string[] Tail(string path, int count = 150)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            string text = LogTail.Read(f, count);
            return text.Length == 0 ? [] : (text.EndsWith('\n') ? text[..^1] : text).Split('\n');
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
