using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace NoireLib.Browser.Internal;

// Fetches the host zip into the plugin's config directory, one folder per version.
internal static class BrowserRuntime
{
    private static readonly object Sync = new();
    private static bool inProgress;

    public static bool InProgress
    {
        get
        {
            lock (Sync)
                return inProgress;
        }
    }

    public static double Progress { get; private set; }

    public static string Directory(BrowserRuntimeSource source)
        => Path.Combine(NoireService.PluginInterface.GetPluginConfigDirectory(), "NoireBrowser", "host-" + Sanitize(source.Version));

    private static string Sanitize(string version)
    {
        var chars = version.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(chars[i]) && chars[i] != '.' && chars[i] != '-')
                chars[i] = '_';
        }

        return new string(chars);
    }

    public static void Download(BrowserRuntimeSource source, Action onDone)
    {
        lock (Sync)
        {
            if (inProgress)
                return;
            inProgress = true;
        }

        Progress = 0;
        _ = Task.Run(async () =>
        {
            var target = Directory(source);
            var zip = target + ".zip";
            try
            {
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
                using (var response = await http.GetAsync(source.Url, HttpCompletionOption.ResponseHeadersRead))
                {
                    response.EnsureSuccessStatusCode();
                    var total = response.Content.Headers.ContentLength ?? -1L;
                    await using var input = await response.Content.ReadAsStreamAsync();
                    await using var output = File.Create(zip);
                    var buffer = new byte[1 << 16];
                    long done = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read));
                        done += read;
                        if (total > 0)
                            Progress = (double)done / total;
                    }
                }

                if (source.Sha256 is { Length: > 0 } expected)
                {
                    await using var check = File.OpenRead(zip);
                    var digest = Convert.ToHexString(await SHA256.HashDataAsync(check));
                    if (!digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("the browser runtime download does not match its digest");
                }

                if (System.IO.Directory.Exists(target))
                    System.IO.Directory.Delete(target, recursive: true);
                ZipFile.ExtractToDirectory(zip, target);
                File.Delete(zip);
                NoireLogger.LogInfo($"Browser runtime {source.Version} unpacked.", "[Browser] ");
                onDone();
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "The browser runtime download failed.", "[Browser] ");
                try
                {
                    File.Delete(zip);
                }
                catch (Exception)
                {
                }
            }
            finally
            {
                lock (Sync)
                    inProgress = false;
            }
        });
    }
}
