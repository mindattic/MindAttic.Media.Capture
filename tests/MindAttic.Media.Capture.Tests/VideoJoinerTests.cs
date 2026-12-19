using MindAttic.Media.Capture.Output;
using NUnit.Framework;

namespace MindAttic.Media.Capture.Tests;

/// <summary>The parts of one followed recording join into one MP4 with audio (M.CAPT-T363).</summary>
public class VideoJoinerTests
{
    [Test]
    public void Parts_of_different_sizes_are_letterboxed_to_one_size_and_concatenated_with_audio()
    {
        var args = VideoJoiner.Args([@"C:\a.mp4", @"C:\b.mp4"], @"C:\all.mp4", 2560, 1440, audio: true, "libx264");
        var filter = args[args.IndexOf("-filter_complex") + 1];
        Assert.That(filter, Does.Contain("[0:v]scale=2560:1440:force_original_aspect_ratio=decrease").And.Contain("pad=2560:1440"));
        Assert.That(filter, Does.Contain("[1:a]aresample=48000"));
        Assert.That(filter, Does.EndWith("[v0][a0][v1][a1]concat=n=2:v=1:a=1[v][a]"));
        Assert.That(args, Does.Contain("[a]").And.Contain("aac"));
        Assert.That(args[^1], Is.EqualTo(@"C:\all.mp4"));
    }

    [Test]
    public void Without_audio_only_the_picture_is_joined()
    {
        var args = VideoJoiner.Args([@"C:\a.mp4", @"C:\b.mp4"], @"C:\all.mp4", 1920, 1080, audio: false, "libx264");
        Assert.That(args[args.IndexOf("-filter_complex") + 1], Does.EndWith("concat=n=2:v=1:a=0[v]").And.Not.Contain(":a]"));
        Assert.That(args, Does.Not.Contain("aac").And.Not.Contain("[a]"));
    }
}
