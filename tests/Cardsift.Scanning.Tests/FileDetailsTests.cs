using System.Security.Principal;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

public class FileDetailsTests
{
    private static List<JsonElement> Scan(TempFolder t) =>
        [.. File.ReadAllLines(Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
        }, null, CancellationToken.None).ReportPath).Select(l => JsonElement.Parse(l))];

    [Fact]
    public void Findings_carry_modified_time_size_and_owner()
    {
        using var t = new TempFolder();
        string path = t.Write("cards.txt", $"{TestCards.Visa}\n{TestCards.Amex}\n");
        var written = new DateTime(2024, 3, 15, 9, 30, 0, DateTimeKind.Local);
        File.SetLastWriteTime(path, written);

        List<JsonElement> findings = [.. Scan(t).Where(r => r.GetProperty("type").GetString() == "finding")];
        Assert.Equal(2, findings.Count);
        foreach (JsonElement f in findings)
        {
            DateTimeOffset modified = f.GetProperty("modified").GetDateTimeOffset();
            Assert.Equal(new DateTimeOffset(written), modified);
            Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(written), modified.Offset); // local time with its offset
            Assert.Equal(new FileInfo(path).Length, f.GetProperty("size").GetInt64());

            // Files a test creates belong to the current user, or to Administrators when elevated.
            string owner = f.GetProperty("owner").GetString()!;
            using WindowsIdentity me = WindowsIdentity.GetCurrent();
            string admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Translate(typeof(NTAccount)).Value;
            Assert.Contains(owner, new[] { me.Name, admins });
        }
    }

    [Fact]
    public void Scan_start_and_end_are_local_time_with_offset()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "x");
        List<JsonElement> records = Scan(t);
        foreach (DateTimeOffset time in new[]
        {
            records[0].GetProperty("started").GetDateTimeOffset(),
            records[^1].GetProperty("ended").GetDateTimeOffset(),
        })
        {
            Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(time), time.Offset);
            Assert.True(Math.Abs((DateTimeOffset.Now - time).TotalMinutes) < 5);
        }

        // The raw text carries the offset, so a reader sees local clock time.
        string started = records[0].GetProperty("started").GetString()!;
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?([+-]\d\d:\d\d|Z)$", started);
    }

    [Fact]
    public void Missing_file_has_empty_details()
    {
        FileDetails d = new FileDetailsReader().Read(Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        Assert.Null(d.Modified);
        Assert.Null(d.Size);
        Assert.Null(d.Owner);
    }

    [Fact]
    public void Unknown_accounts_are_shown_as_their_id_and_names_are_remembered()
    {
        var reader = new FileDetailsReader();
        var unknown = new SecurityIdentifier("S-1-5-21-1-2-3-4242");
        Assert.Equal("S-1-5-21-1-2-3-4242", reader.Name(unknown));

        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        string name = reader.Name(system);
        Assert.Contains("\\", name, StringComparison.Ordinal); // "NT AUTHORITY\SYSTEM", localized on some Windows
        Assert.Same(name, reader.Name(system));
    }
}
