using System;
using System.IO;
using Remold.App;
using Remold.App.ViewModels.BuildPage;
using Remold.Core.Project;
using Xunit;

namespace Remold.Core.Tests;

/// <summary>What the Build page says when a build stops for a reason it did not write for the modder: each
/// cause the modder can act on names its own way out, and the rest say plainly that the fault is the app's.</summary>
[Collection("UiCulture")]
public sealed class BuildStopSentenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "remold-build-stop-" + Guid.NewGuid().ToString("N"));

    public BuildStopSentenceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            foreach (string file in Directory.GetFiles(_root)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void A_refusal_is_shown_in_its_own_words()
    {
        Assert.Equal("the refusal's own sentence",
            BuildFailureReason.Of(new AuthoredRefusalException("the refusal's own sentence")));
    }

    [Fact]
    public void A_file_another_program_holds_says_to_close_it()
    {
        string path = Path.Combine(_root, "held.bin");
        IOException held;
        using (new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            held = Assert.ThrowsAny<IOException>(() => File.ReadAllBytes(path));

        Assert.Equal(Strings.BuildFailedFileInUse, BuildFailureReason.Of(held));
        Assert.Equal(Strings.BuildFailedFileInUse,
            BuildFailureReason.Of(new IOException("locked range", unchecked((int)0x80070021))));
    }

    [Fact]
    public void A_file_windows_will_not_open_for_writing_says_to_close_or_unlock_it()
    {
        string path = Path.Combine(_root, "read-only.bin");
        File.WriteAllBytes(path, new byte[] { 1 });
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var denied = Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllBytes(path, new byte[] { 2 }));

        Assert.Equal(Strings.BuildFailedFileInUse, BuildFailureReason.Of(denied));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070))]
    [InlineData(unchecked((int)0x80070027))]
    public void A_full_disk_says_to_free_space(int hresult)
    {
        Assert.Equal(Strings.BuildFailedDiskFull, BuildFailureReason.Of(new IOException("full", hresult)));
    }

    [Fact]
    public void Any_other_failure_says_the_error_is_unexpected()
    {
        Assert.Equal(Strings.BuildFailedPlainly,
            BuildFailureReason.Of(new InvalidOperationException("an internal invariant broke")));
        Assert.Equal(Strings.BuildFailedPlainly,
            BuildFailureReason.Of(new FileNotFoundException("gone", "missing.bin")));
        Assert.Equal(Strings.BuildFailedPlainly, BuildFailureReason.Of(new IOException("unclassified")));
    }

    [Fact]
    public void The_stop_sentences_read_as_written()
    {
        Assert.Equal("the disk is full. Free some space, then build again", Strings.BuildFailedDiskFull);
        Assert.Equal("a file the build reads or writes is open in another program, or is read-only. Close any "
            + "program using the mod's files, then build again", Strings.BuildFailedFileInUse);
        Assert.Equal("an unexpected error occurred. Report it to the developer with the build log",
            Strings.BuildFailedPlainly);
        Assert.Equal("Doll Remolding Lab couldn't work out how to build this because one of its own checks "
            + "failed. This is a bug in the app, not a problem with the mod. Report it to the developer",
            CoreStrings.PlanInternalGuard);
    }
}
