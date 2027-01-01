using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// The fused lane: which pipelines run inside Invoke-BashFusedPipeline. What can be fused is decided in FusedLane.cs.
public static partial class PsEmitter
{
    // ── Fused-pipeline lane (PERF phase 2) ───────────────────────────────────
    // Detection logic lives in FusedLane.cs; what stays here is the emitter's own
    // thread-affine state the lane's decision reads (the capture depth below, and
    // the FusionEnabledOverride test seam), passed in explicitly at the call site.

    /// <summary>
    /// Depth of the current command / process substitution nesting. Fusion only
    /// applies to a terminal-bound pipeline (<c>_captureDepth == 0</c>): inside
    /// <c>$(…)</c> / <c>&lt;(…)</c> the output never crosses the IPC return path,
    /// so batching buys nothing and would change the captured object shape.
    /// </summary>
    [ThreadStatic]
    private static int _captureDepth;

    /// <summary>
    /// Test seam: force the fused lane on/off for the current thread, bypassing the
    /// <c>PSBASH_FUSED</c> env read. <c>[ThreadStatic]</c> so a test toggling it
    /// cannot race a fusable-pipeline transpile running on another xUnit thread.
    /// </summary>
    // Assigned only from the test assembly (InternalsVisibleTo); the compiler
    // can't see that cross-assembly, hence the CS0649 suppression.
#pragma warning disable CS0649
    [ThreadStatic]
    internal static bool? FusionEnabledOverride;
#pragma warning restore CS0649

    /// <summary>
    /// Test seam forwarder for the fused lane's pure kill-switch parse
    /// (<see cref="FusedLane.IsFusionDisabledByEnvValue"/>). Kept on
    /// <see cref="PsEmitter"/> because the transpiler test suite addresses it here.
    /// </summary>
    internal static bool IsFusionDisabledByEnvValue(string? value)
        => FusedLane.IsFusionDisabledByEnvValue(value);

    /// <summary>
    /// The pipeline whose emitted text is <paramref name="body"/> as one <c>Invoke-BashFusedPipeline</c> call, or null when it
    /// stays a PowerShell pipeline.
    /// </summary>
    private static string? TryEmitFusedPipeline(Command.Pipeline pipeline, string body, bool perStage, bool entryScope)
    {
        // Fused lane: an all-mapped, terminal-bound, plain-`|` pipeline runs inside
        // Invoke-BashFusedPipeline so its output returns to the launcher in a few
        // large batched frames instead of one IPC frame per line. IsFusablePipeline
        // already excludes negated pipelines, so this never collides with the
        // negation tail below.
        // Inside a compound's stdin scope the first stage reads the shared queue (a feed the
        // compiled cores know nothing about), so the chain stays on the plain pipeline.
        // Eval/source'd code is not terminal-bound: its output feeds the caller's pipes, redirects and
        // substitutions, and a fused batch renders its record boundary as the platform newline (CRLF on
        // Windows) — . f | wc -c counted the extra CR.
        if (_captureDepth != 0
            || perStage
            || entryScope
            || _context == TranspileContext.Eval
            || !FusedLane.IsFusionEnabled(FusionEnabledOverride)
            || !FusedLane.IsFusablePipeline(pipeline))
            return null;

        // Phase-2b: also emit a structured stage list when every stage's args are
        // plain compile-time literals, so the runtime can run a true streaming
        // line→line chain (no per-line PSObject). Any non-literal arg (variable,
        // command-sub, glob, brace expansion) leaves the stage list off and the
        // cmdlet uses the phase-2a scriptblock (still batched, still correct).
        var stages = FusedLane.TryBuildFusedStages(pipeline);
        return stages is null
            ? $"Invoke-BashFusedPipeline {{ {body} }}"
            : $"Invoke-BashFusedPipeline -Stages {stages} -Fallback {{ {body} }}";
    }
}
