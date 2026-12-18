namespace NoireLib.BrowserHost;

/// <summary>The default surface: one page filling the texture.</summary>
public sealed class PageSurface : HostSurface
{
    private readonly PageView page;

    /// <summary>Creates the page and starts loading.</summary>
    public PageSurface(SurfaceSetup setup)
        : base(setup)
    {
        var region = Renderer.CreateRegion(0, Renderer.Height, overlay: false);
        page = new PageView(this, Resolve(setup.Url), region) { Muted = setup.Muted, Zoom = setup.Zoom };
        Track(page);
        page.Create();
    }

    /// <summary>The page.</summary>
    public PageView Page => page;

    /// <inheritdoc/>
    public override PageView? ActivePage => page;

    /// <inheritdoc/>
    protected override void DisposePages() => page.Dispose();
}
