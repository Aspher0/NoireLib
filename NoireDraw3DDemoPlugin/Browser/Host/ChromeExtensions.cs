using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// Chrome extensions from the Web Store, as Chromium-based browsers fetch them: the package from Google's public update
// service, checked against its signed id, unpacked with its public key so the id stays the store's, and loaded when
// Chromium starts (so an install, a removal or a toggle restarts the host). Updates are staged and swapped in at start.
internal sealed class ChromeExtensions
{
    private const string UpdateService = "https://clients2.google.com/service/update2/crx";
    private static readonly Regex IdPattern = new("(?<![a-p])([a-p]{32})(?![a-p])", RegexOptions.Compiled);

    private readonly string directory;
    private readonly string listPath;
    private readonly object sync = new();
    private List<Entry> entries = new();

    public sealed class Entry
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public string? Popup { get; set; }
        public string? Options { get; set; }
        public string? Icon { get; set; }
        public bool Pinned { get; set; }
        public bool Removed { get; set; }
    }

    // Where an install stands, for the page that asked.
    public sealed class Job
    {
        public string Id { get; init; } = string.Empty;
        public string State { get; set; } = "downloading";
        public string Name { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }

    private readonly Dictionary<string, Job> jobs = new(StringComparer.Ordinal);

    public ChromeExtensions(string directory)
    {
        this.directory = directory;
        listPath = Path.Combine(directory, "extensions.json");
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            if (File.Exists(listPath))
                entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(listPath)) ?? entries;
        }
        catch (Exception ex)
        {
            HostLog.Warn($"extensions.json unreadable: {ex.Message}");
        }
    }

    public string Directory => directory;

    // A pin changed; the toolbars redraw.
    public event Action? Changed;

    public static string PageUrl(string id, string path) => $"chrome-extension://{id}/{path.TrimStart('/')}";

    public List<Entry> All()
    {
        lock (sync)
            return entries.Where(e => !e.Removed).Select(Copy).ToList();
    }

    public Job? JobFor(string id)
    {
        lock (sync)
            return jobs.GetValueOrDefault(id);
    }

    // A store id inside any text: a bare id, a detail page, an update URL.
    public static string? IdIn(string text)
    {
        var match = IdPattern.Match(text ?? string.Empty);
        return match.Success ? match.Groups[1].Value : null;
    }

    // Before Chromium starts: staged updates replace what they update, removed extensions leave the disk. Returns the
    // folders to load, enabled ones only.
    public List<string> PrepareForStart()
    {
        lock (sync)
        {
            foreach (var entry in entries.ToList())
            {
                var folder = Path.Combine(directory, entry.Id);
                if (entry.Removed)
                {
                    TryDelete(folder);
                    TryDelete(folder + ".next");
                    entries.Remove(entry);
                    continue;
                }

                if (System.IO.Directory.Exists(folder + ".next"))
                {
                    TryDelete(folder);
                    System.IO.Directory.Move(folder + ".next", folder);
                    Describe(entry, folder);
                    HostLog.Info($"extension {entry.Name} updated to {entry.Version}");
                }
                else if (entry.Icon == null && System.IO.Directory.Exists(folder))
                {
                    Describe(entry, folder);
                }
            }

            Save();
            return entries.Where(e => e.Enabled && System.IO.Directory.Exists(Path.Combine(directory, e.Id)))
                .Select(e => Path.Combine(directory, e.Id)).ToList();
        }
    }

    // Downloads, checks and unpacks; then the host restarts to load it. The job tells the page how it went.
    public Job Install(string id, string chromiumVersion, Action<string> installed)
    {
        Job job;
        lock (sync)
        {
            if (jobs.TryGetValue(id, out var running) && running.State == "downloading")
                return running;

            job = new Job { Id = id };
            jobs[id] = job;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var package = await Download(id, chromiumVersion, CancellationToken.None);
                var staging = Path.Combine(directory, id + ".install");
                TryDelete(staging);
                Unpack(package, id, staging);

                lock (sync)
                {
                    var existing = entries.FirstOrDefault(e => e.Id == id);
                    var folder = Path.Combine(directory, id);
                    // A loaded extension's files stay put until the next start.
                    var target = existing != null && !existing.Removed && System.IO.Directory.Exists(folder) ? folder + ".next" : folder;
                    TryDelete(target);
                    System.IO.Directory.Move(staging, target);

                    var entry = existing ?? new Entry { Id = id };
                    entry.Removed = false;
                    entry.Enabled = true;
                    Describe(entry, target);
                    if (existing == null)
                        entries.Add(entry);
                    Save();
                    job.Name = entry.Name;
                    job.State = "installed";
                }

                HostLog.Info($"extension {job.Name} ({id}) installed");
                installed(job.Name);
            }
            catch (Exception ex)
            {
                job.State = "failed";
                job.Error = ex.Message;
                HostLog.Warn($"extension {id} not installed: {ex.Message}");
            }
        });

        return job;
    }

    // The extension's name when it changed, null otherwise.
    public string? SetEnabled(string id, bool enabled)
    {
        lock (sync)
        {
            var entry = entries.FirstOrDefault(e => e.Id == id && !e.Removed);
            if (entry == null || entry.Enabled == enabled)
                return null;

            entry.Enabled = enabled;
            Save();
            return entry.Name;
        }
    }

    public bool SetPinned(string id, bool pinned)
    {
        lock (sync)
        {
            var entry = entries.FirstOrDefault(e => e.Id == id && !e.Removed);
            if (entry == null || entry.Pinned == pinned)
                return false;

            entry.Pinned = pinned;
            Save();
        }

        Changed?.Invoke();
        return true;
    }

    // The toolbar icon's file, inside the extension's folder.
    public string? IconFile(string id)
    {
        string? icon;
        lock (sync)
            icon = entries.FirstOrDefault(e => e.Id == id && !e.Removed)?.Icon;
        if (icon == null)
            return null;

        var folder = Path.GetFullPath(Path.Combine(directory, id)) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(folder, icon.TrimStart('/')));
        return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
    }

    // The extension's name when it was installed, null otherwise.
    public string? Remove(string id)
    {
        lock (sync)
        {
            var entry = entries.FirstOrDefault(e => e.Id == id && !e.Removed);
            if (entry == null)
                return null;

            entry.Removed = true;
            Save();
            return entry.Name;
        }
    }

    // In the background after start: a newer version is staged for the next start.
    public void CheckUpdates(string chromiumVersion)
    {
        List<Entry> current;
        lock (sync)
            current = entries.Where(e => !e.Removed).Select(Copy).ToList();
        if (current.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            using var http = Client();
            foreach (var entry in current)
            {
                try
                {
                    var url = $"{UpdateService}?response=updatecheck&prodversion={chromiumVersion}&acceptformat=crx3&x={Uri.EscapeDataString($"id={entry.Id}&v={entry.Version}&uc")}";
                    var xml = await http.GetStringAsync(url);
                    var version = Regex.Match(xml, "<updatecheck[^>]*\\sversion=\"([^\"]+)\"").Groups[1].Value;
                    if (version.Length == 0 || !Newer(version, entry.Version))
                        continue;

                    var package = await Download(entry.Id, chromiumVersion, CancellationToken.None);
                    var staging = Path.Combine(directory, entry.Id + ".next");
                    TryDelete(staging);
                    Unpack(package, entry.Id, staging);
                    HostLog.Info($"extension {entry.Name} {version} staged for the next start");
                }
                catch (Exception ex)
                {
                    HostLog.Warn($"extension {entry.Name} update check: {ex.Message}");
                }
            }
        });
    }

    private static async Task<byte[]> Download(string id, string chromiumVersion, CancellationToken token)
    {
        using var http = Client();
        var url = $"{UpdateService}?response=redirect&prodversion={chromiumVersion}&acceptformat=crx2,crx3&x={Uri.EscapeDataString($"id={id}&installsource=ondemand&uc")}";
        var bytes = await http.GetByteArrayAsync(url, token);
        if (bytes.Length < 16)
            throw new InvalidDataException("the store has no package for this id");
        return bytes;
    }

    private static HttpClient Client()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NoireBrowser/1.0");
        return http;
    }

    // CRX3: "Cr24", version 3, the header's length, a protobuf header with the signing keys and the signed id, then a zip.
    private static void Unpack(byte[] package, string id, string folder)
    {
        if (package.Length < 12 || Encoding.ASCII.GetString(package, 0, 4) != "Cr24")
            throw new InvalidDataException("not a Chrome extension package");

        var version = BitConverter.ToUInt32(package, 4);
        if (version != 3)
            throw new InvalidDataException($"package format {version} is not supported");

        var headerLength = (int)BitConverter.ToUInt32(package, 8);
        var header = package.AsSpan(12, headerLength);
        var publicKey = DeveloperKey(header, id) ?? throw new InvalidDataException("no key in the package signs this id");

        System.IO.Directory.CreateDirectory(folder);
        using (var zip = new ZipArchive(new MemoryStream(package, 12 + headerLength, package.Length - 12 - headerLength), ZipArchiveMode.Read))
        {
            var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            foreach (var item in zip.Entries)
            {
                var path = Path.GetFullPath(Path.Combine(folder, item.FullName));
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("the package names a file outside its folder");
                if (item.FullName.EndsWith('/'))
                {
                    System.IO.Directory.CreateDirectory(path);
                    continue;
                }

                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                item.ExtractToFile(path, overwrite: true);
            }
        }

        // The key in the manifest gives an unpacked extension the store's id instead of one from its path.
        var manifestPath = Path.Combine(folder, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
        manifest["key"] = Convert.ToBase64String(publicKey);
        File.WriteAllText(manifestPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    // The header's RSA and ECDSA proofs carry public keys; the developer's is the one whose hash is the id.
    private static byte[]? DeveloperKey(ReadOnlySpan<byte> header, string id)
    {
        var keys = new List<byte[]>();
        var position = 0;
        while (position < header.Length)
        {
            var tag = ReadVarint(header, ref position);
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (wire != 2)
                throw new InvalidDataException("unexpected header encoding");

            var length = (int)ReadVarint(header, ref position);
            var value = header.Slice(position, length);
            position += length;
            if (field is 2 or 3)
            {
                // AsymmetricKeyProof: field 1 is the public key.
                var inner = 0;
                while (inner < value.Length)
                {
                    var innerTag = ReadVarint(value, ref inner);
                    var innerLength = (int)ReadVarint(value, ref inner);
                    if (innerTag >> 3 == 1)
                        keys.Add(value.Slice(inner, innerLength).ToArray());
                    inner += innerLength;
                }
            }
        }

        foreach (var key in keys)
        {
            if (IdOf(key) == id)
                return key;
        }

        return null;
    }

    // An extension id is the first 16 bytes of its key's SHA-256, each nibble written a to p.
    private static string IdOf(byte[] publicKey)
    {
        var hash = SHA256.HashData(publicKey);
        var builder = new StringBuilder(32);
        for (var i = 0; i < 16; i++)
        {
            builder.Append((char)('a' + (hash[i] >> 4)));
            builder.Append((char)('a' + (hash[i] & 0xF)));
        }

        return builder.ToString();
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int position)
    {
        ulong value = 0;
        var shift = 0;
        while (true)
        {
            var b = data[position++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return value;
            shift += 7;
        }
    }

    // Name, version, description, popup, options and toolbar icon from the manifest, its __MSG_ names resolved.
    private static void Describe(Entry entry, string folder)
    {
        try
        {
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json")))!.AsObject();
            var messages = Messages(folder, (string?)manifest["default_locale"]);
            entry.Name = Localize((string?)manifest["name"], messages) ?? entry.Id;
            entry.Version = (string?)manifest["version"] ?? string.Empty;
            entry.Description = Localize((string?)manifest["description"], messages) ?? string.Empty;
            entry.Popup = (string?)(manifest["action"]?["default_popup"] ?? manifest["browser_action"]?["default_popup"]);
            entry.Options = (string?)(manifest["options_ui"]?["page"] ?? manifest["options_page"]);
            entry.Icon = IconOf(manifest["action"]?["default_icon"] ?? manifest["browser_action"]?["default_icon"]) ?? IconOf(manifest["icons"]);
        }
        catch (Exception ex)
        {
            HostLog.Warn($"extension {entry.Id} manifest: {ex.Message}");
        }
    }

    // One path, or the smallest of a size map that stays sharp on a 32 px button.
    private static string? IconOf(JsonNode? icon)
    {
        if (icon is JsonValue value)
            return (string?)value;
        if (icon is not JsonObject sizes)
            return null;

        var ranked = sizes.Select(p => (Size: int.TryParse(p.Key, out var s) ? s : 0, Path: (string?)p.Value)).Where(p => p.Path != null).OrderBy(p => p.Size).ToList();
        return (ranked.FirstOrDefault(p => p.Size >= 32).Path ?? ranked.LastOrDefault().Path);
    }

    private static Dictionary<string, string> Messages(string folder, string? locale)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(locale))
            return result;

        var path = Path.Combine(folder, "_locales", locale, "messages.json");
        if (!File.Exists(path))
            return result;

        foreach (var (key, value) in JsonNode.Parse(File.ReadAllText(path))!.AsObject())
        {
            if ((string?)value?["message"] is { } message)
                result[key] = message;
        }

        return result;
    }

    private static string? Localize(string? text, Dictionary<string, string> messages)
    {
        if (text == null || !text.StartsWith("__MSG_", StringComparison.Ordinal) || !text.EndsWith("__", StringComparison.Ordinal))
            return text;

        return messages.GetValueOrDefault(text[6..^2], text);
    }

    private static bool Newer(string candidate, string current)
        => Version.TryParse(candidate, out var a) && Version.TryParse(current, out var b) ? a > b : !string.Equals(candidate, current, StringComparison.Ordinal);

    private static void TryDelete(string folder)
    {
        try
        {
            if (System.IO.Directory.Exists(folder))
                System.IO.Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex)
        {
            HostLog.Warn($"{folder}: {ex.Message}");
        }
    }

    private static Entry Copy(Entry e) => new()
    {
        Id = e.Id, Name = e.Name, Version = e.Version, Description = e.Description, Enabled = e.Enabled, Popup = e.Popup, Options = e.Options, Icon = e.Icon, Pinned = e.Pinned, Removed = e.Removed,
    };

    private void Save()
    {
        try
        {
            File.WriteAllText(listPath, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            HostLog.Warn($"extensions.json not saved: {ex.Message}");
        }
    }
}
