using System.IO.Compression;
using KCAS.Admin.Data;

namespace KCAS.Admin.Tests;

public sealed class ClientPopulationSnapshotTests
{
    [Fact]
    public void ArchiveKeepsBraBasesSeparateAndDoesNotInferTerminationOrAcceptance()
    {
        var date = new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc);
        var rows = new ClientPopulationSnapshot.Row[]
        {
            new(1, "001", ClientCategories.NaturalPerson, ClientLifecycleStatuses.Current,
                false, false, null, date, "reviewer", true, 0m, false, false),
            new(2, "002", ClientCategories.Trust, ClientLifecycleStatuses.Historical,
                true, false, null, date, "=2+2", false, 100m, false, false),
            new(3, "003", ClientCategories.NaturalPerson, ClientLifecycleStatuses.Unreviewed,
                false, true, null, null, null, false, null, true, true),
            new(4, "004", ClientCategories.NaturalPerson, ClientLifecycleStatuses.Current,
                false, true, null, date, "reviewer", true, 500m, false, true)
        };
        var decisions = new ClientPopulationSnapshot.Decision[] { new(4, 12, "Accepted", date, true) };
        var bytes = ClientPopulationSnapshot.BuildArchive(rows, decisions, date, "kcas.test:8443", null, null);
        using var archive = new ZipArchive(new MemoryStream(bytes));
        Assert.Equal(3, archive.Entries.Count);
        var summary = Read("01-population-summary.csv");
        Assert.Contains("\"All client records\",\"4\",\"3\",\"75.0\",\"2\",\"2\",\"1\"", summary);
        Assert.Contains("\"Lifecycle: Current\",\"2\",\"2\",\"100.0\"", summary);
        Assert.Contains("\"Positive recorded ZAR value\",\"2\",\"1\",\"50.0\",\"1\",\"1\",\"1\"", summary);
        Assert.Contains("\"Acceptance required, no decision on file\",\"1\"", summary);
        var register = Read("02-client-reference-register-restricted.csv");
        Assert.Contains("\"Historical\",\"Positive\",\"Yes\"", register);
        Assert.Contains("\"Current\",\"Zero\"", register);
        Assert.Contains("\"Unreviewed\",\"Not recorded\"", register);
        Assert.Contains("\"'=2+2\"", register);
        Assert.Contains("\"Imported source history\"", register);
        Assert.Contains("\"/clients/2/verification\"", register);
        Assert.Contains("does not certify", Read("03-scope-and-sampling.txt"));

        string Read(string name)
        {
            using var reader = new StreamReader(archive.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }
    }
}
