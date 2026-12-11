using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace FlowVPN;

internal static class UpdateChecks
{
    sealed class StalledBody(byte[] firstHalf) : MemoryStream(firstHalf)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == Length)
                await Task.Delay(Timeout.Infinite, token);
            return await base.ReadAsync(buffer, token);
        }
    }

    sealed class InterruptedPackage(byte[] bytes) : HttpMessageHandler
    {
        public List<long?> Offsets { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var offset = request.Headers.Range?.Ranges.Single().From;
            Offsets.Add(offset);
            if (offset is null)
            {
                var stalled = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledBody(bytes[..(bytes.Length / 2)])) };
                stalled.Content.Headers.ContentLength = bytes.Length;
                return Task.FromResult(stalled);
            }
            var remaining = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes[(int)offset.Value..]) };
            remaining.Content.Headers.ContentRange = new(offset.Value, bytes.Length - 1, bytes.Length);
            return Task.FromResult(remaining);
        }
    }
    sealed class SizedResponseHandler(int bodySize, int declaredSize) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[bodySize]) };
            response.Content.Headers.ContentLength = declaredSize;
            return Task.FromResult(response);
        }
    }
    sealed class RedirectHandler(string target = "http://example.test/unsafe") : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var result = new HttpResponseMessage(HttpStatusCode.Redirect);
            result.Headers.Location = new Uri(target);
            return Task.FromResult(result);
        }
    }
    public static async Task Run()
    {
        var passed = new List<string>();
        void Check(bool test, string name)
        {
            if (!test)
                throw new Exception("Update test failed: " + name);
            passed.Add(name);
        }
        void Reject(Action action, string name)
        {
            try
            {
                action();
            }
            catch (InvalidDataException) { passed.Add(name); return; }
            throw new Exception("Invalid update accepted: " + name);
        }
        var identity = new UpdateIdentity("FlowVPN.Preview", "CN=FlowVPN Development", "x64", new(1, 2, 0, 0));
        var channel = new UpdateChannel { Id = "preview", PackageName = identity.Name, FeedUrl = "https://example.test/preview/latest.json" };
        UpdateRelease Release() => new()
        {
            SchemaVersion = 1,
            Channel = "preview",
            Version = "1.2.1.0",
            CoreVersion = "1.14.4",
            PackageName = identity.Name,
            Publisher = identity.Publisher,
            Architecture = "x64",
            MinimumWindowsBuild = 19041,
            SizeBytes = 100,
            Sha256 = new string('A', 64),
            PackageUrl = "https://example.test/releases/update.msix",
            AppInstallerUrl = "https://example.test/preview/FlowVPN.appinstaller",
            Notes = "Test release"
        };
        UpdateRelease Parse(UpdateRelease value) => UpdateProtocol.Parse(JsonSerializer.Serialize(value), channel, identity, 26100);
        Check(Parse(Release()).Version == "1.2.1.0", "Matching release accepted");
        foreach (string url in new[] { "http://example.test/x", "file:///C:/update.msix", "https://user:pass@example.test/x", "https://example.test/x#fragment" })
            Reject(() => UpdateProtocol.Https(url), "Unsafe URL rejected: " + url.Split(':')[0] + "/" + passed.Count);
        foreach (string version in new[] { "1.2.3", "1.2.3.65536", "-1.0.0.0", "latest" })
            Reject(() => UpdateProtocol.Version4(version), "Malformed version rejected: " + version);
        var bad = Release();
        bad.Channel = "stable";
        Reject(() => Parse(bad), "Wrong channel rejected");
        bad = Release();
        bad.Publisher = "CN=Someone Else";
        Reject(() => Parse(bad), "Wrong publisher rejected");
        bad = Release();
        bad.PackageName = "OtherApp";
        Reject(() => Parse(bad), "Wrong package rejected");
        bad = Release();
        bad.Architecture = "arm64";
        Reject(() => Parse(bad), "Wrong architecture rejected");
        bad = Release();
        bad.MinimumWindowsBuild = 99999;
        Reject(() => Parse(bad), "Newer OS requirement rejected");
        bad = Release();
        bad.SizeBytes = UpdateProtocol.MaxPackageBytes + 1;
        Reject(() => Parse(bad), "Oversized package rejected");
        bad = Release();
        bad.Sha256 = "missing";
        Reject(() => Parse(bad), "Missing checksum rejected");
        bad = Release();
        bad.PackageUrl = "https://example.test/installer.exe";
        Reject(() => Parse(bad), "Non-MSIX target rejected");
        var release = Release();
        Check(UpdateProtocol.CanStage(false, true, false, identity, release), "New version can stage in installed full app");
        Check(!UpdateProtocol.CanStage(true, true, false, identity, release), "Preview cannot install even with an available release");
        Check(!UpdateProtocol.CanStage(false, false, false, identity, release), "Portable build cannot install");
        Check(!UpdateProtocol.CanStage(false, true, true, identity, release), "Busy operation blocks staging");
        release.Version = "1.2.0.0";
        Check(!UpdateProtocol.CanStage(false, true, false, identity, release), "Same version not reinstalled");
        release.Version = "1.1.9.0";
        Check(!UpdateProtocol.CanStage(false, true, false, identity, release), "Downgrade blocked");
        byte[] Package(string name, bool signature = true)
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("AppxManifest.xml").Open()))
                    writer.Write($"<Package xmlns=\"http://schemas.microsoft.com/appx/manifest/foundation/windows10\"><Identity Name=\"{name}\" Publisher=\"CN=FlowVPN Development\" Version=\"1.2.1.0\" ProcessorArchitecture=\"x64\"/></Package>");
                // This is only a parser fixture. It is never submitted to Windows deployment.
                if (signature)
                {
                    using var writer = new StreamWriter(zip.CreateEntry("AppxSignature.p7x").Open());
                    writer.Write("fixture");
                }
            }
            return memory.ToArray();
        }
        void Validate(byte[] bytes, UpdateRelease info)
        {
            using var memory = new MemoryStream(bytes);
            UpdateProtocol.ValidatePackage(memory, info);
        }
        UpdateRelease Describe(byte[] bytes)
        {
            var r = Release();
            r.SizeBytes = bytes.Length;
            r.Sha256 = Convert.ToHexString(SHA256.HashData(bytes));
            return r;
        }
        var package = Package(identity.Name);
        release = Describe(package);
        Validate(package, release);
        passed.Add("Package metadata matches feed; OS signature check remains separate");
        var cache = Directory.CreateDirectory(Path.Combine(Store.Data, "updates"));
        string cached = Path.Combine(cache.FullName, release.Sha256 + ".msix");
        string abandoned = Path.Combine(cache.FullName, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) + ".msix.partial");
        string unrelated = Path.Combine(cache.FullName, Guid.NewGuid().ToString("N") + ".msix.partial");
        try
        {
            File.WriteAllBytes(cached, package);
            File.WriteAllBytes(abandoned, [1]);
            File.WriteAllBytes(unrelated, [2]);
            File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-2));
            using var handler = new RedirectHandler();
            using var client = new HttpClient(handler);
            string result = await UpdateTransport.Download(client, release, null, CancellationToken.None);
            Check(result == cached && handler.Requests == 0 && !File.Exists(abandoned) && File.Exists(unrelated),
                "Reusing a verified MSIX clears abandoned package staging files and preserves unrelated files");
        }
        finally { File.Delete(cached); File.Delete(abandoned); File.Delete(unrelated); }
        using (var interrupted = new InterruptedPackage(package))
        using (var client = new HttpClient(interrupted) { Timeout = TimeSpan.FromMilliseconds(250) })
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            try
            {
                string result = await UpdateTransport.Download(client, release, null, timeout.Token);
                Check(interrupted.Offsets.SequenceEqual(new long?[] { null, package.Length / 2 }) &&
                    (await File.ReadAllBytesAsync(result)).SequenceEqual(package),
                    "A stalled MSIX body times out and resumes the verified package at the persisted byte offset");
                Check(await UpdateTransport.Download(client, release, null, timeout.Token) == result && interrupted.Offsets.Count == 2,
                    "The completed package is reusable without further network access");
            }
            finally { File.Delete(cached); }
        }
        var changed = package.ToArray();
        changed[^1] ^= 1;
        Reject(() => Validate(changed, release), "Changed download rejected by SHA-256");
        Reject(() => Validate(package[..^1], release), "Truncated download rejected");
        var other = Package("OtherApp");
        Reject(() => Validate(other, Describe(other)), "Package identity rechecked inside archive");
        var unsigned = Package(identity.Name, false);
        Reject(() => Validate(unsigned, Describe(unsigned)), "Unsigned archive rejected before deployment");
        using (var source = new MemoryStream(new byte[11]))
        using (var target = new MemoryStream())
        {
            try
            {
                await UpdateTransport.CopyBounded(source, target, 10, null, CancellationToken.None);
                throw new Exception("Unbounded download accepted");
            }
            catch (InvalidDataException) { passed.Add("Streaming response limit enforced"); }
        }
        using (var source = new MemoryStream(new byte[5]))
        using (var target = new MemoryStream())
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            try
            {
                await UpdateTransport.CopyBounded(source, target, 10, null, cancel.Token);
                throw new Exception("Cancelled transfer continued");
            }
            catch (OperationCanceledException) { passed.Add("Download cancellation respected"); }
        }
        foreach (var target in new[] { "https://elsewhere.invalid/data", "https://raw.githubusercontent.com/other-publisher/rules/main/data" })
        {
            using var redirect = new RedirectHandler(target);
            using var local = new HttpClient(redirect);
            bool rejected = false;
            try
            {
                await BoundedHttp.DownloadRule(local, "https://raw.githubusercontent.com/runetfreedom/russia-blocked-geosite/main/data", 32, default, null, "Test");
            }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected && redirect.Requests == 1, "Built-in rule downloads stop before requesting a redirected resource");
        }
        using (var handler = new RedirectHandler())
        using (var client = new HttpClient(handler))
        {
            try
            {
                await UpdateTransport.Feed(client, "https://example.test/feed", CancellationToken.None);
                throw new Exception("HTTPS downgrade accepted");
            }
            catch (InvalidDataException) { Check(handler.Requests == 1, "Redirect to HTTP rejected before second request"); }
        }
        using (var client = new HttpClient(new SizedResponseHandler(10, 10)))
            Check((await BoundedHttp.Download(client, "https://example.test/rules", 10, CancellationToken.None)).Length == 10, "A valid bounded HTTPS response is preserved");
        using (var handler = new RedirectHandler())
        using (var client = new HttpClient(handler))
        {
            try
            {
                await BoundedHttp.Download(client, "https://example.test/outline-key", 1024, CancellationToken.None);
                throw new Exception("Dynamic key HTTPS downgrade accepted");
            }
            catch (InvalidDataException) { Check(handler.Requests == 1, "Dynamic key/repository HTTPS downgrade is rejected before requesting the insecure target"); }
        }
        foreach (var sample in new[] { (Body: 11, Declared: 11), (Body: 11, Declared: 10), (Body: 9, Declared: 10) })
        {
            using var client = new HttpClient(new SizedResponseHandler(sample.Body, sample.Declared));
            try
            {
                await BoundedHttp.Download(client, "https://example.test/rules", 10, CancellationToken.None);
                throw new Exception("Oversized or truncated repository response accepted");
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { passed.Add($"Repository response bounds enforced: body={sample.Body}, declared={sample.Declared}"); }
        }
        Store.Atomic(Path.Combine(Store.Data, "update-tests.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            Passed = passed.Count,
            Tests = passed
        }, Store.JsonOptions));
    }
}
