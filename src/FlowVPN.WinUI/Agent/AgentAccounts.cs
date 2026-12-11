using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FlowVPN;

internal sealed record AgentAccount(string Id, string ProviderId, string Name, string BaseUrl, bool Enabled,
    string? VpnProfileId, bool FromEnvironment = false, string ModelId = "")
{
    public override string ToString() => Name;
}

internal static class AgentAccounts
{
    internal const string OpenAiUrl = "https://api.openai.com/v1";
    const string EnvironmentId = "env-openai";
    static readonly object Gate = new();
#if FLOWVPN_AGENT_DEV
    internal sealed record TestStorage(string Directory, Func<string, string?> GetEnvironment);
    internal static readonly AsyncLocal<TestStorage?> TestContext = new();
    static string PathName => Path.Combine(TestContext.Value?.Directory ?? Store.Data, "agent", "accounts.dat");
    static string? ReadEnvironment(string name) => TestContext.Value is { } test
        ? test.GetEnvironment(name) : Environment.GetEnvironmentVariable(name);
#else
    static string PathName => Path.Combine(Store.Data, "agent", "accounts.dat");
    static string? ReadEnvironment(string name) => Environment.GetEnvironmentVariable(name);
#endif
    internal static event Action<string>? Changed;

    sealed record Saved(AgentAccount Account, byte[] Secret);
    sealed record ModelChoice(string ProviderId, string BaseUrl, AgentModel Model);
    sealed class AccountsFile
    {
        public int Version { get; set; } = 1;
        public List<Saved> Items { get; set; } = [];
        public AgentAccount? EnvironmentSettings
        {
            get; set;
        }
        public bool HideEnvironment
        {
            get; set;
        }
        public string? LastAccountId
        {
            get; set;
        }
        public Dictionary<string, ModelChoice> ModelChoices { get; set; } = new(StringComparer.Ordinal);
    }

    internal static IReadOnlyList<AgentAccount> List(bool enabledOnly = false)
    {
        lock (Gate)
        {
            return VisibleAccounts(Load()).Where(account => !enabledOnly || account.Enabled).ToArray();
        }
    }

    static IEnumerable<AgentAccount> VisibleAccounts(AccountsFile file)
    {
        foreach (var item in file.Items)
            yield return item.Account;
        if (EnvironmentAccount(file) is { } env)
            yield return env;
    }

    static bool ValidSelection(AgentModel model) => !string.IsNullOrWhiteSpace(model.Id) && SafeLabel(model.Id, 256) &&
        !string.IsNullOrWhiteSpace(model.Name) && SafeLabel(model.Name, 256) && model.Protocol is "chat-completions" or "responses";

    static AgentModel? RememberedModel(AccountsFile file, AgentAccount account) =>
        file.ModelChoices.TryGetValue(account.Id, out var choice) && choice is { Model: { } model } &&
        choice.ProviderId == account.ProviderId && choice.BaseUrl == account.BaseUrl && model.BaseUrl == account.BaseUrl &&
        ValidSelection(model) && (account.ProviderId != "chatgpt" || model.Protocol == "responses") ? model : null;

    internal static AgentModel? RememberedModel(AgentAccount account)
    {
        lock (Gate)
            return RememberedModel(Load(), account);
    }

    internal static (AgentAccount? Account, AgentModel? Model) DefaultSelection(AgentCatalog catalog)
    {
        AgentAccount? selected;
        lock (Gate)
        {
            var file = Load();
            var enabled = VisibleAccounts(file).Where(a => a.Enabled).ToArray();
            selected = enabled.FirstOrDefault(a => a.Id == file.LastAccountId && RememberedModel(file, a) != null);
            selected ??= enabled.Length == 1 ? enabled[0] : null;
            if (selected == null)
                return (null, null);
            if (RememberedModel(file, selected) is { } remembered)
                return (selected, remembered);
        }
        // Resolve only the configured ID. Custom IDs may work without a catalog entry; capabilities stay conservative.
        if (string.IsNullOrWhiteSpace(selected.ModelId) || !SafeLabel(selected.ModelId, 256))
            return (selected, null);
        var known = catalog.GetCachedModels(selected.ProviderId == "chatgpt" ? "openai" : selected.ProviderId)
            .FirstOrDefault(m => m.Id == selected.ModelId);
        return (selected, new(selected.ModelId, known?.Name ?? selected.ModelId, selected.BaseUrl,
            known?.Tools ?? false, known?.Images ?? false, selected.ProviderId == "chatgpt" ? "responses" : known?.Protocol ?? "chat-completions"));
    }

    internal static void RememberSelection(AgentAccount account, AgentModel model)
    {
        lock (Gate)
        {
            var file = Load();
            if (Active(file, account.Id) != account)
                throw ChangedAccount();
            if (!ValidSelection(model) || account.ProviderId == "chatgpt" && model.Protocol != "responses")
                throw new ArgumentException("Проверьте идентификатор и протокол модели.");
            var choice = new ModelChoice(account.ProviderId, account.BaseUrl, model with
            {
                BaseUrl = account.BaseUrl
            });
            if (file.LastAccountId == account.Id && file.ModelChoices.GetValueOrDefault(account.Id) == choice)
                return;
            file.ModelChoices[account.Id] = choice;
            file.LastAccountId = account.Id;
            Write(file);
        }
    }

    static void ForgetModel(AccountsFile file, string id)
    {
        file.ModelChoices.Remove(id);
        if (file.LastAccountId == id)
            file.LastAccountId = null;
    }

    internal static AgentAccount GetAccount(string id)
    {
        lock (Gate)
            return Active(Load(), id);
    }

    internal static string GetKey(string id)
    {
        lock (Gate)
        {
            var file = Load();
            return Key(file, Active(file, id));
        }
    }

    internal static string GetKey(AgentAccount expected)
    {
        lock (Gate)
        {
            var file = Load();
            var account = Active(file, expected.Id);
            if (expected != account)
                throw ChangedAccount();
            return Key(file, account);
        }
    }

    // The caller owns this per-operation client and disables automatic redirects.
    internal static void ApplyEnvironmentHeaders(AgentAccount account, HttpClient http)
    {
        const string organizationHeader = "OpenAI-Organization", projectHeader = "OpenAI-Project";
        var headers = http.DefaultRequestHeaders;
        headers.Remove(organizationHeader);
        headers.Remove(projectHeader);
        if (!account.FromEnvironment || account.BaseUrl != OpenAiUrl)
            return;
        lock (Gate)
        {
            if (Active(Load(), account.Id) != account)
                throw ChangedAccount();
            string? organization = EnvironmentHeader("OPENAI_ORG_ID");
            string? project = EnvironmentHeader("OPENAI_PROJECT_ID");
            if (organization != null)
                headers.Add(organizationHeader, organization);
            if (project != null)
                headers.Add(projectHeader, project);
        }
    }

    static string? EnvironmentHeader(string variable)
    {
        string? value = ReadEnvironment(variable);
        if (string.IsNullOrEmpty(value))
            return null;
        if (value.Length > 256 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new InvalidOperationException("Проверьте идентификатор в переменной " + variable + ".");
        return value;
    }

    static string Key(AccountsFile file, AgentAccount account)
    {
        if (account.ProviderId == "chatgpt")
            throw new InvalidOperationException("Для ChatGPT требуется вход в аккаунт.");
        if (account.FromEnvironment)
            return ReadEnvironment("OPENAI_API_KEY")?.Trim() is { Length: > 0 } key
                ? ValidateKey(key) : throw ChangedAccount();
        return Reveal(file.Items.Single(item => item.Account.Id == account.Id).Secret);
    }

    internal static AgentAccount Save(AgentAccount account, string? apiKey = null) => SaveCore(account, apiKey, false);

    internal static AgentAccount SaveOAuth(AgentAccount account, string credentialJson) => SaveCore(account, credentialJson, true);

    static AgentAccount SaveCore(AgentAccount requested, string? secret, bool oauth)
    {
        AgentAccount account;
        lock (Gate)
        {
            var file = Load();
            if (requested.Id == EnvironmentId)
            {
                var env = EnvironmentAccount(file) ?? throw ChangedAccount();
                if (secret != null || requested.BaseUrl != env.BaseUrl || requested.ProviderId != env.ProviderId)
                    throw new InvalidOperationException("Адрес и ключ этого подключения задаются в переменных окружения.");
                account = Clean(requested with
                {
                    FromEnvironment = true
                });
                file.EnvironmentSettings = account;
            }
            else
            {
                if (requested.FromEnvironment)
                    throw ChangedAccount();
                var previous = file.Items.SingleOrDefault(item => item.Account.Id == requested.Id);
                if (previous == null && !string.IsNullOrEmpty(requested.Id))
                    throw ChangedAccount();
                account = Clean(requested with
                {
                    Id = previous?.Account.Id ?? Guid.NewGuid().ToString("N")
                });
                if (previous != null && (previous.Account.BaseUrl != account.BaseUrl || previous.Account.ProviderId != account.ProviderId))
                    ForgetModel(file, account.Id);
                bool isOAuth = account.ProviderId == "chatgpt";
                if (oauth && !isOAuth || !oauth && isOAuth && secret != null)
                    throw new InvalidOperationException("Способ авторизации не соответствует провайдеру.");
                if (secret == null && (previous == null || previous.Account.BaseUrl != account.BaseUrl ||
                    previous.Account.ProviderId != account.ProviderId))
                    throw new InvalidOperationException(isOAuth ? "Войдите через ChatGPT." : "Введите API-ключ для этого адреса.");
                byte[] encrypted = secret == null ? previous!.Secret :
                    Protect(oauth ? ValidateSession(secret) : ValidateKey(secret.Trim()));
                file.Items.RemoveAll(item => item.Account.Id == account.Id);
                file.Items.Add(new Saved(account, encrypted));
            }
            Write(file);
        }
        Changed?.Invoke(account.Id);
        return account;
    }

    internal static string? GetOAuthCredential(string id)
    {
        lock (Gate)
        {
            var file = Load();
            if (Active(file, id).ProviderId != "chatgpt")
                return null;
            return Reveal(file.Items.Single(item => item.Account.Id == id).Secret);
        }
    }

    internal static void SetOAuthCredential(string id, string json, string? expectedPreviousJson = null)
    {
        lock (Gate)
        {
            var file = Load();
            if (Active(file, id).ProviderId != "chatgpt")
                throw ChangedAccount();
            int index = file.Items.FindIndex(item => item.Account.Id == id);
            var saved = file.Items[index];
            if (expectedPreviousJson != null && !string.Equals(expectedPreviousJson, Reveal(saved.Secret), StringComparison.Ordinal))
                throw ChangedAccount();
            file.Items[index] = saved with
            {
                Secret = Protect(ValidateSession(json))
            };
            Write(file);
        }
    }

    internal static void SetEnabled(string id, bool enabled)
    {
        lock (Gate)
        {
            var file = Load();
            if (id == EnvironmentId)
            {
                var account = EnvironmentAccount(file) ?? throw ChangedAccount();
                file.EnvironmentSettings = account with
                {
                    Enabled = enabled
                };
            }
            else
            {
                int index = file.Items.FindIndex(item => item.Account.Id == id);
                if (index < 0)
                    throw ChangedAccount();
                var saved = file.Items[index];
                file.Items[index] = saved with
                {
                    Account = saved.Account with
                    {
                        Enabled = enabled
                    }
                };
            }
            Write(file);
        }
        Changed?.Invoke(id);
    }

    internal static string? Delete(string id)
    {
        string? oauth = null;
        lock (Gate)
        {
            var file = Load();
            if (id == EnvironmentId)
            {
                file.HideEnvironment = true;
                file.EnvironmentSettings = null;
            }
            else
            {
                var saved = file.Items.SingleOrDefault(item => item.Account.Id == id);
                if (saved == null)
                    return null;
                if (saved.Account.ProviderId == "chatgpt")
                    oauth = Reveal(saved.Secret);
                file.Items.Remove(saved);
            }
            ForgetModel(file, id);
            Write(file);
        }
        Changed?.Invoke(id);
        return oauth;
    }

    internal static bool CanRestoreEnvironment
    {
        get
        {
            lock (Gate)
            {
                var file = Load();
                if (!file.HideEnvironment)
                    return false;
                file.HideEnvironment = false;
                return EnvironmentAccount(file) != null;
            }
        }
    }

    internal static void RestoreEnvironment()
    {
        lock (Gate)
        {
            var file = Load();
            if (!file.HideEnvironment)
                return;
            file.HideEnvironment = false;
            Write(file);
        }
        Changed?.Invoke(EnvironmentId);
    }

    static AgentAccount Active(AccountsFile file, string id)
    {
        var account = id == EnvironmentId ? EnvironmentAccount(file) : file.Items.Find(item => item.Account.Id == id)?.Account;
        return account is { Enabled: true } ? account : throw ChangedAccount();
    }

    static AgentAccount? EnvironmentAccount(AccountsFile file)
    {
        if (file.HideEnvironment || string.IsNullOrWhiteSpace(ReadEnvironment("OPENAI_API_KEY")))
            return null;
        string? value = ReadEnvironment("OPENAI_BASE_URL");
        string baseUrl;
        try
        {
            baseUrl = NormalizeBaseUrl(string.IsNullOrWhiteSpace(value) ? OpenAiUrl : value);
        }
        catch (ArgumentException) { return null; }
        if (file.EnvironmentSettings is { } saved && saved.BaseUrl == baseUrl)
            return saved;
        return new(EnvironmentId, baseUrl == OpenAiUrl ? "openai" : "custom", "OpenAI · окружение",
            baseUrl, baseUrl == OpenAiUrl && file.EnvironmentSettings?.Enabled != false, null, true);
    }

    static AgentAccount Clean(AgentAccount a)
    {
        string url = NormalizeBaseUrl(a.BaseUrl);
        if (a.ProviderId == "chatgpt" && url != OpenAiUrl)
            throw new ArgumentException("Вход через ChatGPT работает только на официальном адресе OpenAI.");
        if (!AgentCatalog.ValidId(a.ProviderId))
            throw new ArgumentException("Выберите провайдера.");
        string name = a.Name?.Trim() ?? "";
        if (name.Length == 0)
            name = AgentCatalog.ProviderName(a.ProviderId) ?? new Uri(url).Host;
        string model = a.ModelId?.Trim() ?? "";
        if (!SafeLabel(name, 160) || !SafeLabel(model, 256) || !SafeLabel(a.VpnProfileId ?? "", 128))
            throw new ArgumentException("Проверьте название подключения и идентификатор модели.");
        return a with
        {
            Name = name,
            BaseUrl = url,
            ModelId = model,
            VpnProfileId = string.IsNullOrWhiteSpace(a.VpnProfileId) ? null : a.VpnProfileId
        };
    }

    internal static string NormalizeBaseUrl(string input)
    {
        string text = input?.Trim() ?? "";
        if (text.Length > 2048 || text.Any(char.IsControl) || text.IndexOfAny(['\\', '{', '}', '#', '?']) >= 0 ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || string.IsNullOrEmpty(uri.Host))
            throw new ArgumentException("Введите HTTPS-адрес API без пароля, параметров и фрагмента.");
        return uri.AbsoluteUri.TrimEnd('/');
    }

    internal static bool SafeLabel(string text, int limit) =>
        text.Length <= limit && !text.Any(c => char.IsControl(c) || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069');
    static string ValidateKey(string key) =>
        key.Length is > 0 and <= 16384 && !key.Any(c => c <= ' ' || c >= 127) ? key : throw new ArgumentException("Проверьте API-ключ.");
    static string ValidateSession(string json) =>
        json.Length is > 0 and <= 128 * 1024 ? json : throw new ArgumentException("Некорректная сессия ChatGPT.");
    static InvalidOperationException ChangedAccount() => new("Подключение изменено или отключено. Выберите его ещё раз.");

    static AccountsFile Load()
    {
        byte[] encrypted;
        try
        {
            using var file = new FileStream(PathName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is < 1 or > 8 * 1024 * 1024)
                throw new InvalidDataException("Не удалось прочитать подключения ИИ.");
            encrypted = new byte[(int)file.Length];
            file.ReadExactly(encrypted);
        }
        catch (DirectoryNotFoundException) { return new(); }
        catch (FileNotFoundException) { return new(); }
        byte[] clear = Native.Unprotect(encrypted);
        try
        {
            var settings = JsonSerializer.Deserialize<AccountsFile>(clear);
            return settings is { Version: 1, Items: not null, ModelChoices: not null } ? settings :
                throw new InvalidDataException("Версия хранилища подключений ИИ не поддерживается.");
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    static void Write(AccountsFile file)
    {
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(file);
        try
        {
            if (clear.Length > 6 * 1024 * 1024)
                throw new InvalidOperationException("Хранилище подключений ИИ заполнено.");
            Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
            Store.Atomic(PathName, Native.Protect(clear));
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    static byte[] Protect(string secret)
    {
        byte[] clear = Encoding.UTF8.GetBytes(secret);
        try
        {
            return Native.Protect(clear);
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    static string Reveal(byte[] encrypted)
    {
        byte[] clear = Native.Unprotect(encrypted);
        try
        {
            return Encoding.UTF8.GetString(clear);
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
