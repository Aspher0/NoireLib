using System;
using System.Collections.Generic;
using System.IO;
using CefSharp;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// Files the pages offer are saved to the downloads folder without a dialog; the chrome shows their progress.
internal sealed class Downloads : IDownloadHandler
{
    private readonly object sync = new();
    private readonly List<Item> items = new();

    public sealed class Item
    {
        public int Id;
        public string Name = string.Empty;
        public string Path = string.Empty;
        public int Percent;
        public bool Done;
        public string Size = string.Empty;
    }

    public Downloads(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
    }

    public string Directory { get; }

    public event Action? Changed;

    public List<Item> Snapshot()
    {
        lock (sync)
            return new List<Item>(items);
    }

    public bool CanDownload(IWebBrowser chromiumWebBrowser, IBrowser browser, string url, string requestMethod) => true;

    public bool OnBeforeDownload(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem, IBeforeDownloadCallback callback)
    {
        if (callback.IsDisposed)
            return false;

        var name = string.IsNullOrEmpty(downloadItem.SuggestedFileName) ? "download" : downloadItem.SuggestedFileName;
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');

        var path = Path.Combine(Directory, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(Directory, $"{stem} ({n}){ext}");

        lock (sync)
            items.Add(new Item { Id = downloadItem.Id, Name = Path.GetFileName(path), Path = path });

        using (callback)
            callback.Continue(path, showDialog: false);
        Changed?.Invoke();
        return true;
    }

    public void OnDownloadUpdated(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem, IDownloadItemCallback callback)
    {
        lock (sync)
        {
            var item = items.Find(i => i.Id == downloadItem.Id);
            if (item == null)
                return;

            item.Percent = Math.Clamp(downloadItem.PercentComplete, 0, 100);
            item.Done = downloadItem.IsComplete || downloadItem.IsCancelled;
            item.Size = Human(downloadItem.TotalBytes > 0 ? downloadItem.TotalBytes : downloadItem.ReceivedBytes);
            if (downloadItem.IsCancelled)
                item.Size = "cancelled";
        }

        Changed?.Invoke();
    }

    private static string Human(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };
}
