using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace KCAS.Admin.Data;

public sealed record AimsStatementUpload(string Name, byte[] Content);
public sealed record AimsStatementSource(string Name, string Hash, int RowCount);
internal sealed record AimsSourceRow(int Row, string ClientNumber, string GivenName, string Surname, string Policy,
    string Product, string Portfolio, string Component, string Fund, decimal MarketValue, string Wrap);
internal sealed record AimsReportedHolding(string Fund, decimal Amount, int[] SourceRows);
internal sealed record AimsReportedPolicy(string Policy, string ClientNumber, string ReportedName, string Product,
    string Source, decimal Reported, decimal Excluded, int BelowThreshold, bool OutOfScope,
    AimsReportedHolding[] Holdings, string? Issue, string? NamedHolder);
internal sealed record AimsMarketValueStatement(AimsStatementSource Source, AimsReportedPolicy[] Policies, int ExcludedRows)
{
    internal const int MaxBytes = 10 * 1024 * 1024;
    private const string Sheet = "ClientMarketValuesPerFund";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly XNamespace Xlsx = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly string[] Required =
        ["cl number", "client name", "client surname", "productname", "policy number", "component code", "name", "market value", "currency type", "wrap name"];

    internal static AimsMarketValueStatement Read(AimsStatementUpload upload, IReadOnlySet<string> exclusions)
    {
        var filename = Path.GetFileName(upload.Name.Replace('\\', '/'));
        if (!filename.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) || filename.Length > 256 ||
            upload.Content.Length is 0 or > MaxBytes)
            throw new ValidationException("Upload the original AIMS Client Market Values Per Fund XLSX (up to 10 MB).");

        try
        {
            using var zip = new ZipArchive(new MemoryStream(upload.Content), ZipArchiveMode.Read);
            if (zip.Entries.Count > 256 || zip.Entries.Sum(e => e.Length) > 64L * 1024 * 1024 ||
                zip.Entries.Any(e => e.FullName.Contains("vbaProject", StringComparison.OrdinalIgnoreCase)))
                throw new ValidationException("The workbook contains macros or exceeds safe size limits.");
            var book = Xml(zip, "xl/workbook.xml");
            var sheet = book.Descendants(Xlsx + "sheet").Where(s =>
                string.Equals((string?)s.Attribute("name"), Sheet, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (sheet.Length != 1) throw new ValidationException($"Expected one {Sheet} worksheet.");
            var relationId = (string?)sheet[0].Attribute(Office + "id");
            var relations = Xml(zip, "xl/_rels/workbook.xml.rels").Root!.Elements()
                .Where(e => (string?)e.Attribute("Id") == relationId).ToArray();
            var target = relations.Length == 1 && (string?)relations[0].Attribute("TargetMode") != "External"
                ? ((string?)relations[0].Attribute("Target") ?? "").Replace('\\', '/') : "";
            var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
            if (!path.StartsWith("xl/worksheets/", StringComparison.Ordinal) || path.Split('/').Contains(".."))
                throw new ValidationException("Invalid AIMS worksheet location.");

            var strings = zip.GetEntry("xl/sharedStrings.xml") is not null
                ? Xml(zip, "xl/sharedStrings.xml").Descendants(Xlsx + "si").Select(CellText).ToArray()
                : [];
            Dictionary<string, string>? columns = null;
            var rows = new List<AimsSourceRow>();
            foreach (var row in Xml(zip, path).Descendants(Xlsx + "row"))
            {
                var number = (int?)row.Attribute("r") ?? 0;
                var cells = row.Elements(Xlsx + "c").ToDictionary(
                    c => Regex.Match((string?)c.Attribute("r") ?? "", "^[A-Z]+").Value, c => c);
                if (columns is null)
                {
                    if (number > 20) break;
                    var candidates = cells.Select(c => (c.Key, Header(Value(c.Value)))).ToLookup(c => c.Item2);
                    if (Required.All(h => candidates.Contains(h)))
                    {
                        if (Required.Any(h => candidates[h].Count() != 1))
                            throw new ValidationException("The AIMS statement has duplicate required column headings.");
                        columns = Required.ToDictionary(h => h, h => candidates[h].Single().Key);
                        if (candidates["portfolio number"].Count() == 1)
                            columns["portfolio number"] = candidates["portfolio number"].Single().Key;
                    }
                    continue;
                }

                if (!Required.Any(h => cells.TryGetValue(columns[h], out var cell) &&
                    (Value(cell) != "" || cell.Element(Xlsx + "f") is not null || (string?)cell.Attribute("t") == "e"))) continue;
                if (Required.Any(h => cells.TryGetValue(columns[h], out var cell) &&
                    (cell.Element(Xlsx + "f") is not null || (string?)cell.Attribute("t") == "e")))
                    throw new ValidationException($"Row {number} contains a formula or Excel error in a required field.");
                string Field(string h) => columns.TryGetValue(h, out var col) && cells.TryGetValue(col, out var cell) ? Value(cell) : "";
                var policy = Field("policy number");
                var client = Field("cl number");
                var product = Field("productname");
                var component = Field("component code");
                var fund = Field("name");
                var wrap = Field("wrap name");
                if (number <= 0 || !Regex.IsMatch(policy, "^[A-Za-z0-9][A-Za-z0-9 /-]{0,39}$") ||
                    client.Length is 0 or > 256 || product.Length is 0 or > 256 || component.Length is 0 or > 256 ||
                    fund.Length is 0 or > 256 || wrap.Length > 256 ||
                    !string.Equals(Field("currency type"), "ZAR", StringComparison.OrdinalIgnoreCase) ||
                    !decimal.TryParse(Field("market value"), NumberStyles.Float, Invariant, out var amount) ||
                    amount is < -100_000_000_000m or > 100_000_000_000m)
                    throw new ValidationException($"Row {number} has an invalid policy, client, fund, currency or market value. Expected ZAR.");
                rows.Add(new(number, client, Field("client name"), Field("client surname"), policy.ToUpperInvariant(),
                    product, Field("portfolio number"), component, fund, amount, wrap));
                if (rows.Count > 20_000) throw new ValidationException("The AIMS statement exceeds 20,000 holding rows.");
            }

            if (columns is null || rows.Count == 0)
                throw new ValidationException("No AIMS Client Market Values Per Fund rows with the required headings were found.");
            var source = new AimsStatementSource(filename, Convert.ToHexString(SHA256.HashData(upload.Content)), rows.Count);
            return Prepare(source, rows, exclusions);

            string Value(XElement cell)
            {
                var value = cell.Element(Xlsx + "v")?.Value ?? "";
                return (((string?)cell.Attribute("t")) switch
                {
                    "s" when int.TryParse(value, NumberStyles.None, Invariant, out var i) && (uint)i < (uint)strings.Length => strings[i],
                    "s" => throw new ValidationException("The AIMS workbook contains an invalid shared string."),
                    "inlineStr" => CellText(cell),
                    _ => value
                }).Trim();
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or ArgumentException or FormatException)
        {
            throw new ValidationException("The file is not a supported AIMS XLSX statement.", ex);
        }
    }

    private static AimsMarketValueStatement Prepare(AimsStatementSource source, List<AimsSourceRow> rows, IReadOnlySet<string> exclusions)
    {
        var named = rows.Select((r, index) => (Row: r, Fund: FundName(rows, index))).ToLookup(x => x.Row.Policy);
        var excludedKeys = exclusions.Select(ClientNumberKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excludedRows = 0;
        var policies = new List<AimsReportedPolicy>();
        foreach (var group in named)
        {
            var first = group.First().Row;
            var included = group.Where(x => !excludedKeys.Contains(ClientNumberKey(x.Row.ClientNumber))).ToArray();
            excludedRows += group.Count() - included.Length;
            var issue = group.Select(x => ClientNumberKey(x.Row.ClientNumber)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1 ||
                group.Select(x => x.Row.Product).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1 ||
                (included.Length != 0 && included.Length != group.Count())
                ? "The statement gives conflicting client numbers, product labels or exclusions for this policy." : null;
            if (issue is null && included.GroupBy(x => (x.Row.Portfolio.ToUpperInvariant(), x.Row.Component.ToUpperInvariant(),
                    x.Row.Fund.ToUpperInvariant(), x.Row.Wrap.ToUpperInvariant())).Any(g => g.Count() > 1))
                issue = "The same portfolio and fund component is reported more than once. Verify the administrator rows.";
            var holdings = included.GroupBy(x => x.Fund, StringComparer.OrdinalIgnoreCase).Select(f =>
                new AimsReportedHolding(f.Key, f.Sum(x => x.Row.MarketValue), f.Select(x => x.Row.Row).ToArray())).ToArray();
            var eligible = holdings.Where(h => h.Amount >= 100 &&
                (!h.Fund.Equals("AIMS Tax Provision", StringComparison.OrdinalIgnoreCase) || h.Amount >= 1000))
                .Select(h => h with { Amount = Money(h.Amount) }).ToArray();
            if (issue is null && holdings.Any(h => h.Amount < 0))
                issue = "A fund total is negative. Check the underlying administrator rows before replacing this policy.";
            var reportedNames = group.Select(x => x.Row.GivenName.Length > 0 && x.Row.Surname.Length > 0
                ? NameKey($"{x.Row.GivenName} {x.Row.Surname}") : "").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            policies.Add(new(first.Policy, first.ClientNumber, $"{first.GivenName} {first.Surname}".Trim(), first.Product, source.Name,
                Money(group.Sum(x => x.Row.MarketValue)), Money(group.Sum(x => x.Row.MarketValue) - eligible.Sum(h => h.Amount)),
                holdings.Length - eligible.Length, included.Length == 0, eligible, issue,
                reportedNames is [{ Length: > 0 } namedHolder] ? namedHolder : null));
        }
        return new(source, policies.ToArray(), excludedRows);
    }

    private static string FundName(IReadOnlyList<AimsSourceRow> rows, int i)
    {
        var row = rows[i];
        if (WrapName(row.Wrap) is { } wrap) return wrap;
        if (!row.Wrap.Equals("Tax Application", StringComparison.OrdinalIgnoreCase)) return row.Fund;
        foreach (var index in new[] { i - 1, i + 1 })
            if (index >= 0 && index < rows.Count && rows[index].Policy == row.Policy && rows[index].Wrap != "")
                return WrapName(rows[index].Wrap) ?? row.Fund;
        return row.Fund;
    }

    private static string? WrapName(string label) =>
        label.StartsWith("Kanaan ", StringComparison.OrdinalIgnoreCase) && label.EndsWith(" Wrap", StringComparison.OrdinalIgnoreCase) &&
        label.Length > 12 ? label[7..^5].Trim() : null;

    private static string Header(string text) => Regex.Replace(text, @"\s+", " ").ToLowerInvariant();
    internal static string NameKey(string name) => Regex.Replace(name.Trim(), @"\s+", " ");
    internal static string ClientNumberKey(string number) =>
        number != "" && number.All(char.IsAsciiDigit) ? number.TrimStart('0').PadLeft(1, '0') : number.ToUpperInvariant();
    private static string CellText(XElement node) => string.Concat(node.Descendants(Xlsx + "t").Select(t => t.Value));
    private static decimal Money(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    private static XDocument Xml(ZipArchive zip, string path)
    {
        using var stream = (zip.GetEntry(path) ?? throw new ValidationException($"The AIMS workbook is missing {path}.")).Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 32L * 1024 * 1024 });
        return XDocument.Load(reader);
    }
}
