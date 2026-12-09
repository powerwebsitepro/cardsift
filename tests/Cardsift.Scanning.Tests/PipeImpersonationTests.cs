using System.IO.Pipes;
using System.Security.Principal;

namespace Cardsift.Scanning.Tests;

/// <summary>
/// A path that cardsift opens can lead to a named pipe (for example through a link swapped in during the scan).
/// The program serving that pipe must not be able to act as cardsift, which runs as administrator.
/// </summary>
public class PipeImpersonationTests
{
    [Fact]
    public void A_pipe_opened_for_backup_reading_cannot_act_as_cardsift() =>
        AssertNotImpersonated(path => BackupRights.Open(path).Dispose());

    [Fact]
    public void A_pipe_opened_to_read_its_reparse_tag_cannot_act_as_cardsift() =>
        AssertNotImpersonated(path => NativeMethods.ReparseTag(path));

    [Fact]
    public void A_pipe_opened_to_check_its_path_cannot_act_as_cardsift() =>
        AssertNotImpersonated(path => PathCheck.FinalPathOf(path));

    private static void AssertNotImpersonated(Action<string> open)
    {
        string name = "cardsift-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task connected = server.WaitForConnectionAsync();
        open($@"\\.\pipe\{name}");
        Assert.True(connected.Wait(TimeSpan.FromSeconds(10)), "cardsift's open never reached the pipe.");

        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        string? actingAs = null;
        try
        {
            server.RunAsClient(() =>
            {
                using WindowsIdentity client = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                actingAs = client.User?.Value;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Refused outright: the server can't act as the client at all.
        }

        Assert.NotEqual(me.User?.Value, actingAs);
    }
}
