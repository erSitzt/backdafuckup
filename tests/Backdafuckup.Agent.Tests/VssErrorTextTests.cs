using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Tests;

/// <summary>VSS errors in words instead of bare codes.</summary>
public sealed class VssErrorTextTests
{
    private const int InsufficientStorage = unchecked((int)0x8004231F);

    [Fact]
    public void A_lack_of_space_names_the_error_what_helps_and_the_free_space_of_the_volumes_the_smallest_first()
    {
        var text = VssErrorText.DescribeFailure(InsufficientStorage, "DoSnapshotSet failed (0x8004231F)",
        [
            new VolumeSpace("D:", 487_404L << 20, 56_827L << 20),
            new VolumeSpace("C:", 487_404L << 20, 239L << 20),
            new VolumeSpace("a volume without a letter", 864L << 20, 73L << 20),
        ]);

        Assert.Equal(
            "DoSnapshotSet failed with VSS_E_INSUFFICIENT_STORAGE (0x8004231F): a volume has too little free space for its shadow copy storage. " +
            "Windows needs at least 320 MB free on it, more when much is written during the backup; free some space on it, or move its shadow copy " +
            "storage to another volume (vssadmin add shadowstorage). Free space: a volume without a letter 73 MB of 864 MB (too little), " +
            "C: 239 MB of 476 GB (too little), D: 55.5 GB of 476 GB.",
            text);
    }

    [Fact]
    public void An_unknown_code_is_named_once_and_without_a_meaning()
    {
        Assert.Equal("PrepareForBackup failed with 0x80004005.", VssErrorText.DescribeFailure(unchecked((int)0x80004005), "PrepareForBackup failed (0x80004005)"));
        Assert.Equal("VSS failed with VSS_E_WRITERERROR_RETRYABLE (0x800423F3).", VssErrorText.DescribeFailure(unchecked((int)0x800423F3), null));
    }

    [Fact]
    public void A_message_of_an_older_agent_gets_the_meaning_of_its_code_once()
    {
        const string old = "Taking the shadow copies failed: DoSnapshotSet failed (0x8004231F) (0x8004231F)";

        var annotated = VssErrorText.Annotate(old);

        Assert.StartsWith(old + " (VSS_E_INSUFFICIENT_STORAGE: a volume has too little free space for its shadow copy storage.", annotated, StringComparison.Ordinal);
        Assert.Equal(annotated, VssErrorText.Annotate(annotated));
        Assert.Equal("The agent did not answer.", VssErrorText.Annotate("The agent did not answer."));
    }
}
