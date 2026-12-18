namespace NoireLib.Draw3D;

/// <summary>Latest replay counters and the latest frame on which elapsed time was measured.</summary>
/// <param name="Latest">Most recent completed frame.</param>
/// <param name="LastTimed">Most recent completed frame with timed work.</param>
public readonly record struct Draw3DReplayMeasurements(Draw3DReplayPerformance Latest, Draw3DReplayPerformance? LastTimed);

/// <summary>Logical payload of recorded copy commands, excluding driver alignment and compression.</summary>
/// <param name="Calls">Copy commands recorded.</param>
/// <param name="KnownBytes">Logical bytes for supported resource layouts.</param>
/// <param name="UnknownSizeCalls">Copies with an unsupported texture layout.</param>
public readonly record struct Draw3DReplayCopies(int Calls, long KnownBytes, int UnknownSizeCalls);

/// <summary>Replay work recorded for one layer during one capture stamp.</summary>
/// <param name="Attempts">Layer passes attempted.</param>
/// <param name="CaptureReadAttempts">Attempts that read a nonempty native capture.</param>
/// <param name="ConsumedCaptureStamp">Native capture stamp read, or null when no attempt read one.</param>
/// <param name="FirstExecutionStamp">Capture clock at the first attempt.</param>
/// <param name="LastExecutionStamp">Capture clock at the last attempt.</param>
/// <param name="RecordedDraws">Native draw commands recorded for replay.</param>
/// <param name="SubmittedDraws">Recorded native draws in submitted command lists.</param>
/// <param name="RecordedCopies">Rendering texture copies recorded, excluding diagnostics.</param>
/// <param name="SubmittedCopies">Rendering texture copies submitted, excluding diagnostics.</param>
/// <param name="RenderThreadMs">Sampled elapsed time on the render thread.</param>
public readonly record struct Draw3DReplayLayerCost(int Attempts, int CaptureReadAttempts, int? ConsumedCaptureStamp,
    int? FirstExecutionStamp, int? LastExecutionStamp, int RecordedDraws, int SubmittedDraws,
    Draw3DReplayCopies RecordedCopies, Draw3DReplayCopies SubmittedCopies, double? RenderThreadMs);

/// <summary>One completed frame of optional lighting capture and replay measurements.</summary>
/// <param name="FrameStamp">Completed native capture stamp requested by the replay attempts.</param>
/// <param name="CaptureDrawCallbacks">Native draw callbacks observed by lighting capture.</param>
/// <param name="CapturedRecords">Native records kept for replay.</param>
/// <param name="CaptureDrawRenderThreadMs">Sampled elapsed time in native draw capture callbacks.</param>
/// <param name="CaptureConstantCopies">Constant buffer snapshot copies.</param>
/// <param name="CaptureTextureCopies">Native texture snapshots retained before overwrite.</param>
/// <param name="Opaque">Opaque mesh replay attempts.</param>
/// <param name="Translucent">Translucent mesh replay attempts.</param>
/// <param name="Decal">Decal replay attempts.</param>
public readonly record struct Draw3DReplayPerformance(int FrameStamp, int CaptureDrawCallbacks, int CapturedRecords,
    double? CaptureDrawRenderThreadMs, Draw3DReplayCopies CaptureConstantCopies, Draw3DReplayCopies CaptureTextureCopies,
    Draw3DReplayLayerCost Opaque, Draw3DReplayLayerCost Translucent, Draw3DReplayLayerCost Decal);
