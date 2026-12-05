using KCAS.Admin.Data;

namespace KCAS.Admin.Tests;

public sealed class PerformanceFeeMandateDocumentTests
{
    [Fact]
    public void Resolves_only_the_exact_saved_pdfs_for_each_wrap_inside_the_clients_folder()
    {
        var root = Directory.CreateTempSubdirectory("kcas-mandate-");
        var client = root.CreateSubdirectory("Client");
        var storedFolder = OperatingSystem.IsWindows() ? @"Z:\Kanaan Trust\Clients\Clients\Client" : client.FullName;
        var current = client.CreateSubdirectory("2026");
        var previous = client.CreateSubdirectory("2022");
        var oldPdf = Path.Combine(previous.FullName, "signed.pdf");
        var newPdf = Path.Combine(current.FullName, "signed.pdf");
        var outside = Path.Combine(root.FullName, "outside.pdf");
        try
        {
            foreach (var path in new[] { oldPdf, newPdf, outside }) File.WriteAllText(path, "Synthetic PDF");
            var input = new FeePreparation
            {
                MandateReference = @"2026\signed.pdf",
                Wraps = [
                    new() { Code = "KA9", Input = new() { MandateReference =
                        @"2022\signed.pdf, pp. 3-5, signed 3 March 2022; ../outside.pdf; 2024/signed.pdf" + $"; {outside}" } },
                    new() { Code = "KA6", Input = new() { MandateReference = Path.Combine(storedFolder, "2026", "signed.pdf") } }
                ]
            };

            var found = PerformanceFeeMandateDocuments.Resolve(input, storedFolder, root.FullName).ToList();
            Assert.Collection(found,
                first => { Assert.Equal("KA9", first.Document.Wrap); Assert.Equal(oldPdf, first.Path); },
                second => { Assert.Equal("KA6", second.Document.Wrap); Assert.Equal(newPdf, second.Path); });
            Assert.NotEqual(found[0].Document.Key, found[1].Document.Key);
            Assert.Empty(PerformanceFeeMandateDocuments.Resolve(input, root.FullName, root.FullName));
        }
        finally
        {
            foreach (var path in new[] { oldPdf, newPdf, outside }) File.Delete(path);
            current.Delete(); previous.Delete(); client.Delete(); root.Delete();
        }
    }
}
