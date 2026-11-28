using LUMOS.Sdk;
using LUMOS.UI;
using LUMOS.Core;

namespace LUMOS.App.Recorder;

public static class AppModule
{
    public static readonly LumosAppManifest Manifest = new(
        Id: "recorder",
        DisplayName: "Recorder",
        Version: "1.0.0",
        Category: "Media",
        BrandHex: "#9B2C2C",
        IconGlyph: LumuiDesignTokens.Glyphs.Microphone,
        RequiredPermissions: [LumosPermission.HardwareAudio, LumosPermission.StorageMedia]);

    public static void Register() =>
        LumosAppRegistry.Register(Manifest, static (ctx, subArg) => new RecorderLumosApp(ctx));

    private sealed class RecorderLumosApp(ILumosAppContext ctx) : ILumosApp
    {
        private readonly LumosRecorderApp _inner = new LumosRecorderApp(ctx);

        public String AppId => Manifest.Id;
        public LumosAppManifest Manifest => AppModule.Manifest;
        public Boolean IsCapturingDrag => false;
        public Boolean PreferDarkStatusBar => false;
        public Boolean NeedsPeriodicTick => _inner.NeedsPeriodicTick;
        public Boolean ConsumeAsyncDirty() => _inner.ConsumeDirty();
        public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH) => _inner.Render(fb, hits, th, barH, navH);
        public Boolean HandleAction(HitBox hit, Int32 tapX = 0, Int32 tapY = 0) => _inner.HandleAction(hit.Action, hit.Param, hit.StrParam);
        public Boolean OnHardwareBack() => _inner.OnHardwareBack();
        public void OnVerticalScroll(Int32 deltaY) { _inner.Scroll(-deltaY); }
        public void OnHorizontalScroll(Int32 deltaX) {  }
        public Boolean TryBeginPointerDown(Int32 x, Int32 y) => false;
        public Boolean TryDragMove(Int32 x, Int32 y, Int32 dx, Int32 dy) => false;
        public Boolean TryDragEnd(Int32 x, Int32 y) => false;
        public Boolean TryHandleLongPress(Int32 x, Int32 y) => false;
        public void OnHardwareCameraFocus() {  }
        public void OnHardwareCameraShutter() {  }
        public String? DumpDiagnosticSummary() => null;
        public void Tick() { _inner.Tick(); }
        public void Dispose() { _inner.Dispose(); }
    }
}
