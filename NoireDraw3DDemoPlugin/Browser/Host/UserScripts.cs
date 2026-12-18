using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// Greasemonkey-style scripts from the userscripts folder, injected into the pages their @match and @include name.
// This is the add-on system: Chromium's own extensions need a windowed Chrome runtime, which an offscreen host has not.
internal sealed class UserScripts
{
    private readonly object sync = new();
    private readonly List<Script> scripts = new();
    private DateTime scanned;

    public sealed class Script
    {
        public string File = string.Empty;
        public string Name = string.Empty;
        public string Version = string.Empty;
        public string Description = string.Empty;
        public List<Regex> Matches = new();
        public List<Regex> Excludes = new();
        public bool AtEnd;
        public string Source = string.Empty;
        public bool Enabled = true;
    }

    public UserScripts(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
    }

    public string Directory { get; }

    public List<Script> All()
    {
        Rescan();
        lock (sync)
            return new List<Script>(scripts);
    }

    // The folder is read again at most every few seconds, so a dropped file works without a restart.
    private void Rescan()
    {
        if (DateTime.UtcNow - scanned < TimeSpan.FromSeconds(5))
            return;

        scanned = DateTime.UtcNow;
        var found = new List<Script>();
        try
        {
            foreach (var file in System.IO.Directory.GetFiles(Directory, "*.user.js"))
            {
                var script = Parse(file);
                if (script != null)
                    found.Add(script);
            }
        }
        catch (Exception ex)
        {
            HostLog.Warn($"userscripts: {ex.Message}");
        }

        lock (sync)
        {
            var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in scripts)
            {
                if (!s.Enabled)
                    disabled.Add(s.File);
            }

            scripts.Clear();
            foreach (var s in found)
            {
                s.Enabled = !disabled.Contains(s.File);
                scripts.Add(s);
            }
        }
    }

    public void SetEnabled(string file, bool enabled)
    {
        lock (sync)
        {
            foreach (var s in scripts)
            {
                if (string.Equals(s.File, file, StringComparison.OrdinalIgnoreCase))
                    s.Enabled = enabled;
            }
        }
    }

    private static Script? Parse(string path)
    {
        var text = File.ReadAllText(path);
        var header = Regex.Match(text, @"//\s*==UserScript==(.*?)//\s*==/UserScript==", RegexOptions.Singleline);
        if (!header.Success)
            return null;

        var script = new Script { File = Path.GetFileName(path), Source = text, Name = Path.GetFileNameWithoutExtension(path) };
        foreach (Match m in Regex.Matches(header.Groups[1].Value, @"//\s*@(\w[\w-]*)\s+(.+)"))
        {
            var key = m.Groups[1].Value;
            var value = m.Groups[2].Value.Trim();
            switch (key)
            {
                case "name":
                    script.Name = value;
                    break;
                case "version":
                    script.Version = value;
                    break;
                case "description":
                    script.Description = value;
                    break;
                case "match":
                case "include":
                    script.Matches.Add(Glob(value));
                    break;
                case "exclude":
                    script.Excludes.Add(Glob(value));
                    break;
                case "run-at":
                    script.AtEnd = value.Contains("end", StringComparison.OrdinalIgnoreCase) || value.Contains("idle", StringComparison.OrdinalIgnoreCase);
                    break;
            }
        }

        return script;
    }

    // @match globs: * anywhere, *:// any scheme, *. leading host wildcard.
    private static Regex Glob(string pattern)
    {
        if (pattern.Length > 1 && pattern[0] == '/' && pattern[^1] == '/')
            return new Regex(pattern[1..^1], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var sb = new StringBuilder("^");
        var text = pattern.Replace("*://", "[a-z]+://");
        foreach (var c in text)
        {
            if (c == '*')
                sb.Append(".*");
            else if ("\\.+?()[]{}|$^".IndexOf(c) >= 0)
                sb.Append('\\').Append(c);
            else
                sb.Append(c);
        }

        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    // The scripts a document gets, as one script the shields place in its head with the page's nonce.
    public string InjectionFor(string url)
    {
        Rescan();
        var sb = new StringBuilder();
        lock (sync)
        {
            foreach (var s in scripts)
            {
                if (!s.Enabled || !Applies(s, url))
                    continue;

                sb.Append(';');
                if (s.AtEnd)
                    sb.Append("document.addEventListener('DOMContentLoaded',function(){");
                sb.Append("(function(){try{").Append(s.Source.Replace("</script", "<\\/script")).Append("\n}catch(e){console.error('userscript ").Append(s.Name.Replace("'", "\\'")).Append("',e)}})();");
                if (s.AtEnd)
                    sb.Append("});");
            }
        }

        return sb.ToString();
    }

    private static bool Applies(Script s, string url)
    {
        var any = false;
        foreach (var m in s.Matches)
        {
            if (m.IsMatch(url))
            {
                any = true;
                break;
            }
        }

        if (!any)
            return false;

        foreach (var x in s.Excludes)
        {
            if (x.IsMatch(url))
                return false;
        }

        return true;
    }
}
