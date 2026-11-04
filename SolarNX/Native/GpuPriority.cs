using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SolarNX.Native;

/// <summary>
/// Raises a process's GPU scheduling priority (D3DKMTSetProcessSchedulingPriorityClass) - the
/// graphics kernel then runs its GPU work (Windows.Graphics.Capture copies, hwdownload, NVENC input
/// uploads) ahead of a normal-priority process's. Sunshine does the same for its own process.
///
/// Why: seen live with Valor Mortis (Unreal 5) on its loading/shader-compile screen - the game kept
/// the GPU at 100% and ffmpeg got 23-30 of 60 fps; it queued the rest ("speed=0.65x"), the picture
/// on the Switch fell further behind every second, then 195 queued frames went out at once. The
/// CPU priority is raised as well: the same screen compiles shaders on every core, and ffmpeg
/// converts each frame to YUV on the CPU.
///
/// HIGH, not REALTIME: REALTIME can starve the desktop compositor (the very thing being captured)
/// and is known to upset some drivers. Best-effort - a failure is logged and the stream runs as
/// before.
/// </summary>
public static class GpuPriority
{
    private const int D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH = 4;

    public static void RaiseFor(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.High;
        }
        catch (Exception ex)
        {
            Logger.Log("GpuPriority", $"CPU priority for pid={process.Id} not raised: {ex.Message}");
        }

        try
        {
            var status = D3DKMTSetProcessSchedulingPriorityClass(process.Handle, D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH);
            if (status != 0)
                Logger.Log("GpuPriority", $"GPU priority for pid={process.Id} not raised: NTSTATUS 0x{status:X8}");
        }
        catch (Exception ex)
        {
            Logger.Log("GpuPriority", $"GPU priority for pid={process.Id} not raised: {ex.Message}");
        }
    }

    // Returns an NTSTATUS (0 = success).
    [DllImport("gdi32.dll")]
    private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priority);
}
