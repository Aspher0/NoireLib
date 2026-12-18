using Dalamud.Interface.Colors;
using NoireDraw3DDemoPlugin.Helpers;
using NoireDraw3DDemoPlugin.Windows;
using NoireLib.Browser;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireDraw3DDemoPlugin.Browser;

// The browser's page in the demo: windows in the world running the NoireBrowser host, their controls, and sync
// between them. The page under the cursor takes the cursor; a click gives it the keyboard.
internal sealed class BrowserPage : IDisposable
{
    private static readonly string[] SizeNames = ["1280 x 720", "1920 x 1080", "2560 x 1440", "1080 x 1920 (portrait)"];
    private static readonly (int Width, int Height)[] Sizes = [(1280, 720), (1920, 1080), (2560, 1440), (1080, 1920)];

    private const int LogLines = 40;

    private readonly List<BrowserWindow> windows = new();
    private readonly List<string> log = new();
    private readonly HashSet<BrowserSurface> linked = new();
    private string url = "https://www.youtube.com";
    private string address = string.Empty;
    private int sizeIndex = 1;
    private float width = 3f;
    private float distance = 3f;
    private bool muted;
    private bool logSync = true;
    private int applied;
    private BrowserWindow? selected;

    // Built with the demo window at plugin start: the host warms up then, so a window spawned later opens at once.
    public BrowserPage()
    {
        BrowserApp.Configure();
        NoireBrowser.KeepWarm = true;
    }

    public void Draw()
    {
        windows.RemoveAll(static w => w.IsDisposed);
        linked.RemoveWhere(static s => s.IsDisposed);
        if (selected is { IsDisposed: true })
            selected = null;

        Ui.Section("Host");
        using (Ui.Form("browser.host"))
        {
            var state = NoireBrowser.HostState;
            Ui.Value("State", state.ToString(), state switch
            {
                BrowserHostState.Running => ImGuiColors.HealerGreen,
                BrowserHostState.Missing or BrowserHostState.Crashed => ImGuiColors.DalamudRed,
                _ => ImGuiColors.DalamudGrey3,
            }, "The Chromium process. It starts with the first screen and stops a minute after the last one closes.");
            Ui.Value("Chromium", NoireBrowser.ChromiumVersion.Length > 0 ? NoireBrowser.ChromiumVersion : "-");
            Ui.Value("Windows", windows.Count.ToString());
            Ui.Toggle("Keep warm", static () => NoireBrowser.KeepWarm, static v => NoireBrowser.KeepWarm = v,
                "Chromium runs while no window is open, so a window shows its page the moment it is spawned. On since the plugin started.");
            if (state == BrowserHostState.Missing)
                Ui.Note("NoireBrowser.exe is not in the plugin's NoireBrowser folder.");
        }

        Ui.Section("New screen");
        using (Ui.Form("browser.new"))
        {
            Ui.Text("Page", () => url, v => url = v, "https://", 512, "An address, a site name, or words to search.");
            Ui.Row("Page size", "Pixels the page is laid out at. More pixels: sharper and heavier.");
            Ui.Combo("##browser.size", SizeNames, ref sizeIndex);
            Ui.Slider("Width (m)", () => width, v => width = v, 0.5f, 12f, "Width of the screen in the world. The height follows the page aspect.");
            Ui.Slider("Distance (m)", () => distance, v => distance = v, 1f, 10f, "How far in front of you it appears.");
            Ui.Toggle("Muted", () => muted, v => muted = v);
        }

        Ui.Gap();
        if (Ui.Button("Spawn in front of me", new Vector2(200f * Ui.Scale, 0f)))
            Spawn();

        if (windows.Count == 0)
            return;

        Ui.Section("Windows");
        using (Ui.Form("browser.list"))
        {
            foreach (var window in windows)
            {
                var surface = window.Surface;
                var label = surface.Title.Length > 0 ? surface.Title : surface.Url;
                if (label.Length > 48)
                    label = label[..48] + "...";
                Ui.Row(ReferenceEquals(window, selected) ? "> " + label : label);
                if (Ui.SmallButton($"Select##{surface.Node.Name}{surface.GetHashCode()}"))
                {
                    selected = window;
                    address = surface.Url;
                }
            }
        }

        var currentWindow = selected ?? windows[^1];
        var current = currentWindow.Surface;
        if (selected == null)
            address = current.Url;

        Ui.Section("Selected window");
        using (Ui.Form("browser.selected"))
        {
            Ui.Value("Title", current.Title.Length > 0 ? current.Title : "-");
            Ui.Value("Loading", current.IsLoading ? "yes" : "no", current.IsLoading ? ImGuiColors.DalamudYellow : ImGuiColors.DalamudGrey3);
            Ui.Value("Hovered", current.IsHovered ? "yes" : "no", current.IsHovered ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey3);
            Ui.Value("Keyboard", current.HasFocus ? "on the page (Escape gives it back)" : "the game's", current.HasFocus ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey3);
            Ui.Value("Cursor", current.Cursor.ToString());
            Ui.Value("Frame", current.HasFrame ? "live" : "none yet", current.HasFrame ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey3);
            Ui.Value("Tabs", currentWindow.TabCount.ToString());
            Ui.Value("Blocked", currentWindow.Blocked.ToString(), "Ads, trackers and scripts the shields blocked in the active tab.");

            Ui.Text("Address", () => address, v => address = v, "https://", 512);
            Ui.Row("Navigate");
            if (Ui.SmallButton("Go"))
                current.Navigate(address);
            Dalamud.Bindings.ImGui.ImGui.SameLine();
            using (Ui.Disabled(!current.CanGoBack))
            {
                if (Ui.SmallButton("Back"))
                    current.Back();
            }

            Dalamud.Bindings.ImGui.ImGui.SameLine();
            using (Ui.Disabled(!current.CanGoForward))
            {
                if (Ui.SmallButton("Forward"))
                    current.Forward();
            }

            Dalamud.Bindings.ImGui.ImGui.SameLine();
            if (Ui.SmallButton("New tab"))
                currentWindow.NewTab(address);
            Dalamud.Bindings.ImGui.ImGui.SameLine();
            if (Ui.SmallButton(current.IsLoading ? "Stop" : "Reload"))
            {
                if (current.IsLoading)
                    current.Stop();
                else
                    current.Reload();
            }

            Ui.Toggle("Muted", () => current.Muted, v => current.Muted = v);
            Ui.Toggle("Above everything", () => currentWindow.AboveEverything, v => currentWindow.AboveEverything = v, "The window draws over the world and everyone in it. The title bar's first button toggles it too.");
            Ui.Toggle("Linked", () => linked.Contains(current), v =>
            {
                if (v)
                    linked.Add(current);
                else
                    linked.Remove(current);
            }, "What happens on this screen (scroll, click, typing, media) is replayed on every other linked screen, and theirs on it.");
            Ui.Slider("Zoom", () => current.Zoom, v => current.Zoom = v, 0.5f, 3f, "Page zoom. 1 is the page's own size.");
            Ui.Drag3("Position", () => current.Node.LocalPosition, v => current.Node.LocalPosition = v, 0.05f);
            Ui.Slider("Yaw (deg)", () => Yaw(current.Node.LocalRotation), v => current.Node.LocalRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, v * MathF.PI / 180f), -180f, 180f,
                "Turn about the vertical axis. The page faces the node's +Z.");

            Ui.Row("Keyboard");
            if (Ui.SmallButton(current.HasFocus ? "Give it back" : "Give to the page"))
            {
                if (current.HasFocus)
                    current.Blur();
                else
                    current.Focus();
            }

            Ui.Row("Screen");
            if (Ui.SmallButton("Face me"))
                FaceMe(current);
            Dalamud.Bindings.ImGui.ImGui.SameLine();
            if (Ui.SmallButton("Close"))
            {
                current.Dispose();
                windows.Remove(currentWindow);
                if (ReferenceEquals(selected, currentWindow))
                    selected = null;
            }
        }

        Ui.Section("Sync");
        using (Ui.Form("browser.sync"))
        {
            Ui.Value("Linked screens", linked.Count.ToString(), "Events from one linked screen are applied to the others: the same page follows on each. A plugin forwards them over its own transport the same way.");
            Ui.Value("Events applied", applied.ToString());
            Ui.Toggle("Log events", () => logSync, v => logSync = v);
            Ui.Row("Log");
            if (Ui.SmallButton("Clear"))
                log.Clear();
        }

        if (log.Count > 0)
        {
            using var _ = Ui.Form("browser.log");
            for (var i = log.Count - 1; i >= 0; i--)
                Ui.Row(log[i]);
        }

        Ui.Gap();
        Ui.Note("A first click gives a window the keyboard; then the cursor, the wheel, drags and keys are the page's until Escape or a press elsewhere. A click on the bar above the page shows the gizmo, a drag on it moves the window; its buttons lift the window above the world or close it.");
    }

    // One linked screen's event goes to every other linked screen.
    private void OnSync(BrowserSurface from, string json)
    {
        if (logSync)
        {
            log.Add($"{from.Node.Name}: {(json.Length > 96 ? json[..96] + "..." : json)}");
            if (log.Count > LogLines)
                log.RemoveAt(0);
        }

        if (!linked.Contains(from))
            return;

        foreach (var other in linked)
        {
            if (ReferenceEquals(other, from) || other.IsDisposed)
                continue;

            other.ApplySync(json);
            applied++;
        }
    }

    private void Spawn()
    {
        var (pixelWidth, pixelHeight) = Sizes[Math.Clamp(sizeIndex, 0, Sizes.Length - 1)];
        var forward = DemoPlayerHelper.Forward();
        var height = width * pixelHeight / pixelWidth;
        var position = DemoPlayerHelper.Position() + forward * distance + new Vector3(0f, height * 0.5f + 0.2f, 0f);
        var options = new BrowserOptions
        {
            Url = url,
            PixelWidth = pixelWidth,
            PixelHeight = pixelHeight,
            Width = width,
            Position = position,
            Rotation = FacingRotation(-forward),
            Scene = BrowserApp.Scene,
            Muted = muted,
            Name = $"Browser {windows.Count + 1}",
        };

        var window = new BrowserWindow(NoireBrowser.Create(options));
        window.Surface.SyncEvent += OnSync;
        windows.Add(window);
        selected = window;
        address = window.Surface.Url;
    }

    private static void FaceMe(BrowserSurface surface)
    {
        var toPlayer = DemoPlayerHelper.Position() - surface.Node.LocalPosition;
        toPlayer.Y = 0f;
        if (toPlayer.LengthSquared() < 1e-6f)
            return;

        surface.Node.LocalRotation = FacingRotation(Vector3.Normalize(toPlayer));
    }

    // The page faces the node's +Z: turn +Z onto the direction wanted.
    private static Quaternion FacingRotation(Vector3 direction)
        => Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(direction.X, direction.Z));

    private static float Yaw(Quaternion rotation)
    {
        var forward = Vector3.Transform(Vector3.UnitZ, rotation);
        return MathF.Atan2(forward.X, forward.Z) * 180f / MathF.PI;
    }

    public void Dispose()
    {
        foreach (var window in windows)
            window.Surface.Dispose();
        windows.Clear();
        BrowserApp.Release();
    }
}
