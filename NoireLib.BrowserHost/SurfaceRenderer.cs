using System;
using CefSharp;
using CefSharp.Enums;
using CefSharp.OffScreen;
using CefSharp.Structs;
using NoireLib.Browser.Shared;
using TerraFX.Interop.DirectX;
using Range = CefSharp.Structs.Range;

namespace NoireLib.BrowserHost;

/// <summary>
/// A surface's texture, shared with the plugin: regions painted by their own browsers, an overlay region composed over
/// the others where it is not transparent, and floating regions over everything. Pass a region as a browser's render
/// handler.
/// </summary>
public sealed unsafe class SurfaceRenderer : IDisposable
{
    private readonly SharedDevice device;
    private readonly object sync = new();
    private ID3D11Texture2D* shared;
    private ID3D11Texture2D* view;
    private byte[] page = Array.Empty<byte>();
    private byte[] overlay = Array.Empty<byte>();
    private byte[] scratch = Array.Empty<byte>();
    private readonly System.Collections.Generic.List<Region> floating = new();
    private int width;
    private int height;
    private int overlayRows;
    private bool disposed;

    /// <summary>Creates the textures on the shared device.</summary>
    public SurfaceRenderer(SharedDevice device, int width, int height)
    {
        this.device = device;
        Resize(width, height);
    }

    /// <summary>The shared texture's handle, 0 when it could not be created.</summary>
    public long SharedHandle { get; private set; }

    /// <summary>Paints taken so far.</summary>
    public int Paints;

    /// <summary>Width in pixels.</summary>
    public int Width => width;

    /// <summary>Height in pixels.</summary>
    public int Height => height;

    internal event Action<BrowserCursor>? CursorChanged;

    /// <summary>Replaces the textures; the plugin opens the new handle once the surface announces it.</summary>
    public void Resize(int newWidth, int newHeight)
    {
        newWidth = Math.Clamp(newWidth, 1, 8192);
        newHeight = Math.Clamp(newHeight, 1, 8192);
        lock (sync)
        {
            if (shared != null && width == newWidth && height == newHeight)
                return;

            ReleaseTextures();
            width = newWidth;
            height = newHeight;
            page = new byte[width * height * 4];
            overlay = new byte[width * height * 4];
            scratch = new byte[width * height * 4];
            view = device.CreateViewTexture(width, height);
            shared = device.CreateSharedTexture(width, height, out var handle);
            SharedHandle = shared != null ? handle : 0;
        }
    }

    /// <summary>A region of rows for one browser: a page, or the overlay drawn over the pages.</summary>
    public Region CreateRegion(int y, int regionHeight, bool overlay) => new(this, y, regionHeight, overlay, isFloating: false);

    /// <summary>A rectangle of its own drawn over everything, such as an extension's popup; hidden until <see cref="Region.Place"/>.</summary>
    public Region CreateFloatingRegion() => new(this, 0, 1, overlay: false, isFloating: true);

    /// <summary>The rows the overlay covers, from the top; the pages show through where it is transparent.</summary>
    public void SetOverlayRows(int rows)
    {
        lock (sync)
        {
            rows = Math.Clamp(rows, 0, height);
            var previous = overlayRows;
            overlayRows = rows;
            if (rows < previous && view != null)
            {
                Compose(0, rows, width, previous - rows);
                if (shared != null)
                    device.Publish(shared, view);
            }
        }
    }

    /// <summary>The composed pixels, BGRA, read back from the GPU.</summary>
    public byte[]? ReadBack()
    {
        lock (sync)
            return view == null ? null : device.ReadBack(view, width, height);
    }

    // Writes a paint into the region's copy at its offset, then composes and publishes the touched rows.
    private void Paint(Region region, Rect dirty, IntPtr buffer, int paintWidth, int paintHeight)
    {
        lock (sync)
        {
            if (disposed || view == null || shared == null)
                return;

            var regionHeight = region.Height;
            // A paint for the size before a resize; the next one has the new size.
            if (paintWidth != width || paintHeight != regionHeight)
                return;

            Paints++;

            var x = Math.Clamp(dirty.X, 0, width);
            var y = Math.Clamp(dirty.Y, 0, regionHeight);
            var w = Math.Clamp(dirty.Width, 0, width - x);
            var h = Math.Clamp(dirty.Height, 0, regionHeight - y);
            h = Math.Min(h, height - (region.Y + y));
            if (w <= 0 || h <= 0)
                return;

            Copy(region.IsOverlay ? overlay : page, x, region.Y + y, w, h, (byte*)buffer + (y * paintWidth * 4) + (x * 4), paintWidth * 4);
            Compose(x, region.Y + y, w, h);
            device.Publish(shared, view);
        }
    }

    // A popup (a select box) painted whole over its region at its rectangle. CEF repaints the rows beneath it
    // when it closes, which restores the region's copy.
    private void PaintPopup(Region region, Rect at, IntPtr buffer, int paintWidth, int paintHeight)
    {
        lock (sync)
        {
            if (disposed || view == null || shared == null)
                return;

            var x = Math.Clamp(at.X, 0, width);
            var y = Math.Clamp(at.Y, 0, region.Height);
            var w = Math.Clamp(Math.Min(paintWidth, at.Width), 0, width - x);
            var h = Math.Clamp(Math.Min(paintHeight, at.Height), 0, region.Height - y);
            h = Math.Min(h, height - (region.Y + y));
            if (w <= 0 || h <= 0)
                return;

            Copy(region.IsOverlay ? overlay : page, x, region.Y + y, w, h, (byte*)buffer, paintWidth * 4);
            Compose(x, region.Y + y, w, h);
            device.Publish(shared, view);
        }
    }

    // A floating region's paint goes to its own pixels, then over everything where it is shown.
    private void PaintFloating(Region region, Rect dirty, IntPtr buffer, int paintWidth, int paintHeight)
    {
        lock (sync)
        {
            if (disposed || view == null || shared == null || paintWidth != region.Width || paintHeight != region.Height)
                return;

            Paints++;
            var x = Math.Clamp(dirty.X, 0, region.Width);
            var y = Math.Clamp(dirty.Y, 0, region.Height);
            var w = Math.Clamp(dirty.Width, 0, region.Width - x);
            var h = Math.Clamp(dirty.Height, 0, region.Height - y);
            if (w <= 0 || h <= 0)
                return;

            var pitch = region.Width * 4;
            fixed (byte* dst = region.Pixels)
            {
                for (var row = 0; row < h; row++)
                    Buffer.MemoryCopy((byte*)buffer + ((y + row) * pitch) + (x * 4), dst + ((y + row) * pitch) + (x * 4), w * 4, w * 4);
            }

            if (region.Shown && ComposeClipped(region.X + x, region.Y + y, w, h))
                device.Publish(shared, view);
        }
    }

    // Under sync: shows, moves or hides a floating region, recomposing what it covered and what it covers.
    private void PlaceFloating(Region region, int x, int y, int w, int h, bool show)
    {
        lock (sync)
        {
            var wasShown = region.Shown;
            int oldX = region.X, oldY = region.Y, oldW = region.Width, oldH = region.Height;
            if (w != region.Width || h != region.Height)
                region.Pixels = new byte[Math.Max(1, w) * Math.Max(1, h) * 4];
            region.Set(x, y, w, h, show);

            floating.Remove(region);
            if (show)
                floating.Add(region);

            if (disposed || view == null || shared == null)
                return;

            var touched = wasShown && ComposeClipped(oldX, oldY, oldW, oldH);
            touched |= show && ComposeClipped(x, y, w, h);
            if (touched)
                device.Publish(shared, view);
        }
    }

    private void Copy(byte[] into, int x, int y, int w, int h, byte* source, int sourcePitch)
    {
        var pitch = width * 4;
        fixed (byte* dst = into)
        {
            for (var row = 0; row < h; row++)
                Buffer.MemoryCopy(source + (row * sourcePitch), dst + ((y + row) * pitch) + (x * 4), w * 4, w * 4);
        }
    }

    // A rectangle that may reach past the texture's edges; false when nothing of it is inside.
    private bool ComposeClipped(int x, int y, int w, int h)
    {
        int x0 = Math.Max(0, x), y0 = Math.Max(0, y), x1 = Math.Min(width, x + w), y1 = Math.Min(height, y + h);
        if (x1 <= x0 || y1 <= y0)
            return false;

        Compose(x0, y0, x1 - x0, y1 - y0);
        return true;
    }

    // Rows the overlay covers get it over the page (CEF paints premultiplied alpha); the rest the page alone. Floating
    // regions go over both.
    private void Compose(int x, int y, int w, int h)
    {
        var pitch = width * 4;
        var rowBytes = w * 4;
        fixed (byte* p = page)
        fixed (byte* c = overlay)
        fixed (byte* s = scratch)
        {
            for (var row = 0; row < h; row++)
            {
                var offset = ((y + row) * pitch) + (x * 4);
                var dst = s + (row * rowBytes);
                if (y + row >= overlayRows)
                    Buffer.MemoryCopy(p + offset, dst, rowBytes, rowBytes);
                else
                    Over(c + offset, p + offset, dst, rowBytes);

                for (var i = 0; i < floating.Count; i++)
                {
                    var f = floating[i];
                    var line = y + row - f.Y;
                    int from = Math.Max(x, f.X), to = Math.Min(x + w, f.X + f.Width);
                    if (line < 0 || line >= f.Height || from >= to)
                        continue;

                    fixed (byte* fp = f.Pixels)
                    {
                        var at = dst + ((from - x) * 4);
                        Over(fp + (line * f.Width * 4) + ((from - f.X) * 4), at, at, (to - from) * 4);
                    }
                }
            }

            device.Update(view, x, y, w, h, s, rowBytes);
        }
    }

    // Premultiplied src over under, into dst; dst may be under.
    private static void Over(byte* src, byte* under, byte* dst, int bytes)
    {
        for (var i = 0; i < bytes; i += 4)
        {
            var a = src[i + 3];
            if (a == 255)
            {
                *(uint*)(dst + i) = *(uint*)(src + i);
                continue;
            }

            var keep = 255 - a;
            dst[i] = (byte)(src[i] + ((under[i] * keep + 127) / 255));
            dst[i + 1] = (byte)(src[i + 1] + ((under[i + 1] * keep + 127) / 255));
            dst[i + 2] = (byte)(src[i + 2] + ((under[i + 2] * keep + 127) / 255));
            dst[i + 3] = 255;
        }
    }

    private void ReleaseTextures()
    {
        if (shared != null)
        {
            shared->Release();
            shared = null;
        }

        if (view != null)
        {
            view->Release();
            view = null;
        }

        SharedHandle = 0;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            ReleaseTextures();
        }
    }

    /// <summary>One browser's rows of the surface, or its rectangle when floating. Inactive, its paints are dropped: a background tab.</summary>
    public sealed class Region : IRenderHandler
    {
        private readonly SurfaceRenderer owner;
        private Rect popupRect;
        private bool popupVisible;
        private int floatingWidth = 1;

        internal Region(SurfaceRenderer owner, int y, int height, bool overlay, bool isFloating)
        {
            this.owner = owner;
            Y = y;
            Height = height;
            IsOverlay = overlay;
            IsFloating = isFloating;
        }

        /// <summary>First column; 0 unless floating.</summary>
        public int X { get; private set; }

        /// <summary>First row.</summary>
        public int Y { get; private set; }

        /// <summary>Columns: the surface's width unless floating.</summary>
        public int Width => IsFloating ? floatingWidth : owner.Width;

        /// <summary>Rows.</summary>
        public int Height { get; private set; }

        /// <summary>Whether it is composed over the pages.</summary>
        public bool IsOverlay { get; }

        /// <summary>Whether it is a rectangle drawn over everything, placed with <see cref="Place"/>.</summary>
        public bool IsFloating { get; }

        /// <summary>Whether a floating region is on the texture.</summary>
        public bool Shown { get; private set; }

        internal byte[] Pixels = new byte[4];

        /// <summary>Shows a floating region at a rectangle of the surface; the browser's size follows separately.</summary>
        public void Place(int x, int y, int width, int height)
        {
            if (IsFloating)
                owner.PlaceFloating(this, x, y, Math.Max(1, width), Math.Max(1, height), show: true);
        }

        /// <summary>Takes a floating region off the texture.</summary>
        public void Hide()
        {
            if (IsFloating && Shown)
                owner.PlaceFloating(this, X, Y, Width, Height, show: false);
        }

        internal void Set(int x, int y, int width, int height, bool shown)
        {
            X = x;
            Y = y;
            floatingWidth = width;
            Height = height;
            Shown = shown;
        }

        /// <summary>Whether its paints reach the texture.</summary>
        public bool Active { get; set; } = true;

        /// <summary>Moves or resizes the region; the browser's size follows separately.</summary>
        public void Move(int y, int height)
        {
            Y = y;
            Height = Math.Max(1, height);
        }

        public Rect GetViewRect() => new(0, 0, Width, Height);

        public ScreenInfo? GetScreenInfo() => new ScreenInfo { DeviceScaleFactor = 1f };

        public bool GetScreenPoint(int viewX, int viewY, out int screenX, out int screenY)
        {
            screenX = viewX;
            screenY = viewY;
            return false;
        }

        public void OnAcceleratedPaint(PaintElementType type, Rect dirtyRect, AcceleratedPaintInfo acceleratedPaintInfo)
        {
        }

        public void OnPaint(PaintElementType type, Rect dirtyRect, IntPtr buffer, int width, int height)
        {
            if (!Active)
                return;

            if (IsFloating)
            {
                if (type == PaintElementType.View)
                    owner.PaintFloating(this, dirtyRect, buffer, width, height);
                return;
            }

            if (type == PaintElementType.Popup)
            {
                if (popupVisible)
                    owner.PaintPopup(this, popupRect, buffer, width, height);
                return;
            }

            owner.Paint(this, dirtyRect, buffer, width, height);
        }

        public void OnPopupShow(bool show) => popupVisible = show;

        public void OnPopupSize(Rect rect) => popupRect = rect;

        public void OnCursorChange(IntPtr cursor, CursorType type, CursorInfo customCursorInfo)
        {
            if (Active)
                owner.CursorChanged?.Invoke(Map(type));
        }

        private static BrowserCursor Map(CursorType type) => type switch
        {
            CursorType.Hand => BrowserCursor.Hand,
            CursorType.IBeam or CursorType.VerticalText => BrowserCursor.Text,
            CursorType.Cross => BrowserCursor.Crosshair,
            CursorType.Wait or CursorType.Progress => BrowserCursor.Wait,
            CursorType.NotAllowed or CursorType.NoDrop => BrowserCursor.NotAllowed,
            CursorType.Move or CursorType.Grab or CursorType.Grabbing => BrowserCursor.Move,
            CursorType.NorthResize or CursorType.SouthResize or CursorType.NorthSouthResize or CursorType.RowResize => BrowserCursor.ResizeNS,
            CursorType.EastResize or CursorType.WestResize or CursorType.EastWestResize or CursorType.ColumnResize => BrowserCursor.ResizeEW,
            CursorType.NortheastResize or CursorType.SouthwestResize or CursorType.NortheastSouthwestResize => BrowserCursor.ResizeNESW,
            CursorType.NorthwestResize or CursorType.SoutheastResize or CursorType.NorthwestSoutheastResize => BrowserCursor.ResizeNWSE,
            _ => BrowserCursor.Arrow,
        };

        public bool StartDragging(IDragData dragData, DragOperationsMask mask, int x, int y) => false;

        public void UpdateDragCursor(DragOperationsMask operation)
        {
        }

        public void OnImeCompositionRangeChanged(Range selectedRange, Rect[] characterBounds)
        {
        }

        public void OnVirtualKeyboardRequested(IBrowser browser, TextInputMode inputMode)
        {
        }

        public void Dispose() => Hide();
    }
}
