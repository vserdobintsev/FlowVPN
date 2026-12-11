using System.Text;
using System.Text.RegularExpressions;
namespace FlowVPN;

internal static class UpdateTransport
{
    const string PackageFileName = @"\A[0-9A-Fa-f]{64}\.msix\z";
    const string BackupFileName = @"\A[0-9]{1,5}(\.[0-9]{1,5}){3}-[0-9]{8}T[0-9]{9}-[a-f0-9]{32}\.dat\z";
    static readonly SemaphoreSlim packageGate = new(1, 1);
    public static HttpClient Client(CoreProxy? proxy = null) => BoundedHttp.Client(TimeSpan.FromMinutes(10), proxy);
    internal static async Task CopyBounded(Stream input, Stream output, long limit, IProgress<int>? progress, CancellationToken token)
    {
        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        int last = -1, count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            total += count;
            if (total > limit)
                throw new InvalidDataException("Ответ сервера превышает допустимый размер.");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            int percent = (int)(total * 100 / limit);
            if (percent != last)
            {
                progress?.Report(percent);
                last = percent;
            }
        }
    }
    public static async Task<string> Feed(HttpClient client, string url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await BoundedHttp.Open(client, UpdateProtocol.Https(url), timeout.Token);
        if (response.Content.Headers.ContentLength > 128 * 1024)
            throw new InvalidDataException("Описание выпуска слишком большое.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var memory = new MemoryStream();
        await CopyBounded(stream, memory, 128 * 1024, null, timeout.Token);
        return Encoding.UTF8.GetString(memory.ToArray());
    }
    sealed class PackageProgress(IProgress<int> destination) : IProgress<TransferProgress>
    {
        int last = -1;
        public void Report(TransferProgress value)
        {
            if (value.TotalBytes is > 0 && value.Stage == TransferStage.Downloading)
            {
                int percent = (int)(100L * value.BytesReceived / value.TotalBytes.Value);
                if (percent != last)
                    destination.Report(last = percent);
            }
        }
    }
    public static Task<string> Download(HttpClient client, UpdateRelease release, IProgress<int>? progress, CancellationToken token) =>
        Task.Run(() => PreparePackage(client, release, progress, token), token);
    static async Task<string> PreparePackage(HttpClient client, UpdateRelease release, IProgress<int>? progress, CancellationToken token)
    {
        if (release.SizeBytes is <= 0 or > UpdateProtocol.MaxPackageBytes || !Regex.IsMatch(release.Sha256, @"\A[0-9A-Fa-f]{64}\z"))
            throw new InvalidDataException("Некорректный размер или контрольная сумма обновления.");
        string folder = Path.Combine(Store.Data, "updates");
        string path = Path.Combine(folder, release.Sha256.ToUpperInvariant() + ".msix");
        await packageGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            bool ready = false;
            using (var directory = ModuleFiles.Open(folder, true))
            {
                try
                {
                    using var handle = ModuleFiles.OpenChecked(path, false);
                    using var existing = new FileStream(handle, FileAccess.Read, 65536);
                    if (existing.Length == release.SizeBytes && Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(existing, token))
                        .Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        UpdateProtocol.ValidateManifest(existing, release);
                        ready = true;
                    }
                }
                catch (FileNotFoundException) { }
                catch (InvalidDataException) { } // Revalidate and atomically replace a damaged cached package.
            }
            token.ThrowIfCancellationRequested();
            if (!ready)
                await ResumableDownload.Package(client, release, folder, token, progress == null ? null : new PackageProgress(progress)).ConfigureAwait(false);
            PruneArtifacts(path, "*.msix", PackageFileName, ".partial");
            return path;
        }
        finally { packageGate.Release(); }
    }
    static void PruneArtifacts(string current, string glob, string fileNamePattern, string temporarySuffix)
    {
        var directory = new FileInfo(current).Directory!;
        var cutoff = DateTime.UtcNow.AddDays(-1);
        bool Owned(FileInfo file, string name) =>
            Regex.IsMatch(name, fileNamePattern, RegexOptions.CultureInvariant) && (file.Attributes & FileAttributes.ReparsePoint) == 0;
        try
        {
            using var lease = ModuleFiles.Open(directory.FullName, false);
            var old = directory.EnumerateFiles(glob)
                .Where(f => !f.FullName.Equals(current, StringComparison.OrdinalIgnoreCase) && Owned(f, f.Name))
                .OrderByDescending(f => f.LastWriteTimeUtc).Skip(2);
            var interrupted = directory.EnumerateFiles(glob + temporarySuffix)
                .Where(f => f.LastWriteTimeUtc < cutoff && Owned(f, Path.GetFileNameWithoutExtension(f.Name)));
            foreach (var file in old.Concat(interrupted))
                try
                {
                    lease.Delete(file.Name);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }
    public static void BackupSettings(string version)
    {
        if (!File.Exists(Store.SettingsPath))
            return;
        string folder = Path.Combine(Store.Data, "updates", "settings-backups");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, UpdateProtocol.Version4(version) + "-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".dat");
        string temporary = path + ".tmp";
        try
        {
            using (var source = Store.OpenSettings())
            using (var backup = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(backup);
                backup.Flush(true);
            }
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
        PruneArtifacts(path, "*.dat", BackupFileName, ".tmp");
    }
}
