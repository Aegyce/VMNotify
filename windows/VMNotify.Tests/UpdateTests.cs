using System.Net;
using System.Security.Cryptography;
using System.Text;
using VMNotify;

internal static class UpdateTests
{
    public static async Task Live()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        var folder = Path.Combine(Path.GetTempPath(), "VMNotify-web-update-" + Guid.NewGuid().ToString("N"));
        var updates = new Updates(client, folder);
        foreach (var architecture in new[] { "x86", "x64", "arm64" }) {
            var release = await updates.Check("0.0", architecture, default) ?? throw new Exception("Missing live release");
            Console.WriteLine($"PASS: public web release {release.Version}, {architecture}, {release.Size} bytes");
            Check(await updates.Check(release.Version, architecture, default) == null);
            if (architecture == "x64") {
                try {
                    var downloaded = await updates.Download(release, new Progress<int>(), default);
                    _ = await updates.Verify(downloaded, default);
                    updates.Delete(downloaded);
                    Console.WriteLine("PASS: public installer download and SHA-256 verification (not executed)");
                } finally { if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
            }
        }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(respond(request));
    }
    private static void Check(bool value) { if (!value) throw new Exception("Update regression failed"); }
    public static async Task Run()
    {
        Check(Updates.ParseVersion("1.0").ToString() == "1.0");
        Check(Updates.ParseVersion("1.10") > Updates.ParseVersion("1.9"));
        foreach (var invalid in new[] { "1", "01.0", "1.00", "1.0.0", "1.0-beta", "1.0+build" }) {
            try { Updates.ParseVersion(invalid); throw new Exception("Invalid Windows version accepted: " + invalid); }
            catch (InvalidDataException) { }
        }
        byte[] content = Encoding.UTF8.GetBytes("installer test payload");
        string hash = Convert.ToHexString(SHA256.HashData(content));
        string name = "VMNotify-1.10-win-x64-setup.exe";
        {
            int calls = 0;
            using var fallbackClient = new HttpClient(new Handler(request => {
                calls++;
                Check(request.RequestUri!.Host == "github.com" && request.Headers.Authorization == null);
                if (request.RequestUri.AbsolutePath.EndsWith("/releases/latest")) return new(HttpStatusCode.OK) {
                    RequestMessage = new(HttpMethod.Get, Updates.RepositoryUrl + "/releases/tag/v1.10"), Content = new StringContent("") };
                if (request.RequestUri.AbsolutePath.EndsWith("SHA256SUMS-windows.txt")) return new(HttpStatusCode.OK) { Content = new StringContent(hash + "  " + name + "\r\n") };
                Check(request.Method == HttpMethod.Head && request.RequestUri.AbsolutePath.EndsWith(name));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            }));
            var fallback = new Updates(fallbackClient, "unused");
            var found = await fallback.Check("1.9", "x64", default);
            Check(found?.Sha256 == hash && found.Size == content.Length && calls == 3);
            calls = 0;
            Check(await fallback.Check("1.10", "x64", default) == null && calls == 1);
        }
        foreach (var movedRepository in new[] { "Aegyce/VMNotify", "NewOwner/RenamedNotify" }) {
            string canonical = "https://github.com/" + movedRepository;
            using var movedClient = new HttpClient(new Handler(request => {
                if (request.RequestUri!.AbsolutePath.EndsWith("/releases/latest")) {
                    Check(request.RequestUri.ToString() == Updates.LatestUrl);
                    return new(HttpStatusCode.OK) { RequestMessage = new(HttpMethod.Get, canonical + "/releases/tag/v1.10"), Content = new StringContent("") };
                }
                Check(request.RequestUri.ToString().StartsWith(canonical + "/releases/download/v1.10/", StringComparison.Ordinal));
                if (request.RequestUri.AbsolutePath.EndsWith("SHA256SUMS-windows.txt")) return new(HttpStatusCode.OK) { Content = new StringContent(hash + "  " + name + "\n") };
                Check(request.Method == HttpMethod.Head);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            }));
            var moved = await new Updates(movedClient, "unused").Check("1.9", "x64", default);
            Check(moved?.Url == canonical + "/releases/download/v1.10/" + name);
        }
        foreach (var broken in new[] { "foreign", "http", "port", "userinfo", "bad-path", "three-part", "prerelease", "missing-hash", "duplicate-hash", "missing-size", "oversized" }) {
            using var badClient = new HttpClient(new Handler(request => {
                Check(request.RequestUri!.Host == "github.com");
                if (request.RequestUri.AbsolutePath.EndsWith("/releases/latest")) return new(HttpStatusCode.OK) {
                    RequestMessage = new(HttpMethod.Get, broken == "foreign" ? "https://example.com/Aegyce/VMNotify/releases/tag/v1.10"
                        : broken == "http" ? Updates.RepositoryUrl.Replace("https:", "http:") + "/releases/tag/v1.10"
                        : broken == "port" ? "https://github.com:444/Aegyce/VMNotify/releases/tag/v1.10"
                        : broken == "userinfo" ? "https://user@github.com/Aegyce/VMNotify/releases/tag/v1.10"
                        : broken == "bad-path" ? Updates.RepositoryUrl + "/issues/v1.10"
                        : broken == "three-part" ? Updates.RepositoryUrl + "/releases/tag/v1.10.0"
                        : Updates.RepositoryUrl + "/releases/tag/v1.10" + (broken == "prerelease" ? "-beta" : "")), Content = new StringContent("") };
                if (request.RequestUri.AbsolutePath.EndsWith("SHA256SUMS-windows.txt")) return new(HttpStatusCode.OK) {
                    Content = new StringContent(broken == "oversized" ? new string('x', 65537) : broken == "missing-hash" ? ""
                        : hash + "  " + name + "\n" + (broken == "duplicate-hash" ? hash + "  " + name + "\n" : "")) };
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            }));
            bool failed = false;
            try { await new Updates(badClient, "unused").Check("1.9", "x64", default); }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException) { failed = true; }
            Check(failed);
        }
        var release = new ReleaseUpdate("1.10", name, Updates.RepositoryUrl + "/releases/download/v1.10/" + name, hash, content.Length);
        string folder = Path.Combine(Path.GetTempPath(), "VMNotify-update-test-" + Guid.NewGuid().ToString("N"));
        using var client = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }));
        var service = new Updates(client, folder);
        try
        {
            var item = await service.Download(release, new Progress<int>(), default);
            Check(service.Downloads().Count == 1);
            Check(File.Exists(await service.Verify(item, default)));
            await File.WriteAllTextAsync(Path.Combine(folder, name), "tampered");
            bool rejected = false;
            try { await service.Verify(item, default); } catch (InvalidDataException) { rejected = true; }
            Check(rejected);
            service.Delete(item);
            Check(service.Downloads().Count == 0);
            rejected = false;
            try { await service.Download(release with { Sha256 = new string('0', 64) }, new Progress<int>(), default); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected && !File.Exists(Path.Combine(folder, name + ".partial")));
            using var missing = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            rejected = false;
            try { await new Updates(missing, folder).Check("1.9", "x64", default); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected);
            await service.Download(release, new Progress<int>(), default);
            await File.WriteAllTextAsync(Path.Combine(folder, "VMNotify-1.0-win-x86-setup.exe.partial"), "partial");
            await File.WriteAllTextAsync(Path.Combine(folder, "VMNotify-1.0-win-arm64-setup.exe.json"), "broken metadata");
            await File.WriteAllTextAsync(Path.Combine(folder, "settings.json"), "keep");
            var cleaned = service.DeleteAll();
            Check(cleaned.Deleted == 4 && cleaned.Failed == 0 && service.Downloads().Count == 0);
            Check(File.Exists(Path.Combine(folder, "settings.json")));
            Check(service.DeleteAll() == (0, 0));
            await service.Download(release, new Progress<int>(), default);
            using (var locked = new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.None)) {
                cleaned = service.DeleteAll();
                Check(cleaned.Failed == 1 && File.Exists(Path.Combine(folder, name)));
            }
            Check(service.DeleteAll() == (1, 0));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
                Directory.Delete(folder);
            }
        }
        Console.WriteLine("PASS: version selection, source validation, download integrity, tamper rejection, cleanup and missing release.");
    }
}
