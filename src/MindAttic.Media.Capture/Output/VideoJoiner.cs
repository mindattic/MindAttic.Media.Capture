using System.Globalization;
using MindAttic.Media.Capture.Ffmpeg;
using MindAttic.Media.Capture.Hosting;

namespace MindAttic.Media.Capture.Output;

/// <summary>
/// Joins the parts of one recording (each its own frame size, e.g. before and after a game changed resolution) into one
/// H.264/AAC MP4 (M.CAPT-T363): every part is scaled to fit <c>width</c> x <c>height</c> with its aspect kept and
/// letterboxed, then concatenated with its audio.
/// </summary>
internal static class VideoJoiner
{
    public static async Task<string> JoinAsync(string ffmpeg, IReadOnlyList<string> parts, string output, int width, int height,
        bool audio, ICaptureLog log, CancellationToken ct)
    {
        var present = parts.Where(File.Exists).Select(Path.GetFullPath).ToList();
        if (present.Count == 0) throw new CaptureException(CaptureError.InvalidArgument, "None of the parts to join exist.");
        width = Math.Max(2, width & ~1);
        height = Math.Max(2, height & ~1);
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);

        var encoders = await EncoderProbe.ProbeAsync(ffmpeg, log).ConfigureAwait(false);
        await FfmpegProcess.RunAsync(ffmpeg, Args(present, output, width, height, audio, encoders.H264), log, ct).ConfigureAwait(false);
        if (!File.Exists(output)) throw new CaptureException(CaptureError.FfmpegFailed, $"ffmpeg did not write {output}.");
        log.Info($"Joined {present.Count} part(s) into {output}.");
        return output;
    }

    internal static List<string> Args(IReadOnlyList<string> parts, string output, int width, int height, bool audio, string h264)
    {
        static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
        List<string> args = ["-hide_banner", "-nostats", "-loglevel", "info"];
        foreach (var part in parts) args.AddRange(["-i", part]);
        var filters = new List<string>();
        var inputs = "";
        for (var i = 0; i < parts.Count; i++)
        {
            filters.Add($"[{I(i)}:v]scale={I(width)}:{I(height)}:force_original_aspect_ratio=decrease:flags=lanczos,"
                + $"pad={I(width)}:{I(height)}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p[v{I(i)}]");
            inputs += $"[v{I(i)}]";
            if (audio)
            {
                filters.Add($"[{I(i)}:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[a{I(i)}]");
                inputs += $"[a{I(i)}]";
            }
        }
        filters.Add($"{inputs}concat=n={I(parts.Count)}:v=1:a={(audio ? 1 : 0)}[v]" + (audio ? "[a]" : ""));
        args.AddRange(["-filter_complex", string.Join(";", filters), "-map", "[v]"]);
        if (audio) args.AddRange(["-map", "[a]"]);
        args.AddRange(FfmpegArgs.VideoEncoder(h264, 16));
        if (audio) args.AddRange(["-c:a", "aac", "-b:a", "192k", "-ac", "2"]);
        args.AddRange(["-movflags", "+faststart", "-y", output]);
        return args;
    }
}
