namespace Backdafuckup.HyperV.Tests;

/// <summary>
/// The reason Hyper-V gives for a refused test start, as the restore's warning quotes it: Hyper-V repeats it per component
/// with the VM's name and id (seen on 2026-12-15 on a Windows Server 2025 node without the original's guardian).
/// </summary>
public sealed class HyperVKeyProtectorReasonTests
{
    [Fact]
    public void Hyper_v_repeating_itself_becomes_the_two_sentences_about_the_key_protector()
    {
        const string refused = "'app04-new (key protector test)' failed to start. 'app04-new (key protector test)' could not initialize. " +
                               "The key protector could not be unwrapped. Details are included in the HostGuardianService-Client event log. " +
                               "'app04-new (key protector test)' failed to start. (Virtual machine ID F1B8A0D7-9726-4239-BAF2-A87A1462E297) " +
                               "'app04-new (key protector test)' failed to start worker process: The parameter is incorrect. (0x80070057). " +
                               "(Virtual machine ID F1B8A0D7-9726-4239-BAF2-A87A1462E297) 'app04-new (key protector test)' could not initialize. " +
                               "(Virtual machine ID F1B8A0D7-9726-4239-BAF2-A87A1462E297) The key protector for the virtual machine " +
                               "'app04-new (key protector test)' could not be unwrapped. . Details are included in the HostGuardianService-Client " +
                               "event log. The parameter is incorrect. (0x80070057). (Virtual machine ID F1B8A0D7-9726-4239-BAF2-A87A1462E297)";

        Assert.Equal("The key protector could not be unwrapped. Details are included in the HostGuardianService-Client event log.",
            HyperVRestoreSession.KeyProtectorReason(refused));
    }

    [Theory]
    [InlineData("The key protector could not be unwrapped.", "The key protector could not be unwrapped.")]
    [InlineData("'x' failed to start. The device is not ready. 'x' failed to start.", "the copy failed to start. The device is not ready.")]
    [InlineData("  ", "")]
    public void Other_reasons_keep_their_first_sentences(string refused, string expected) =>
        Assert.Equal(expected, HyperVRestoreSession.KeyProtectorReason(refused));
}
