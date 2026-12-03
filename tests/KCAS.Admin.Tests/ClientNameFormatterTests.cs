using KCAS.Admin.Data;

namespace KCAS.Admin.Tests;

public class ClientNameFormatterTests
{
    [Theory]
    [InlineData("M. J.", "Michael", "Michael James", "Example", ClientCategories.NaturalPerson, "MJ Example")]
    [InlineData(null, "Anna", "Anna Maria (Annie)", "van der Merwe", ClientCategories.NaturalPerson, "AM van der Merwe")]
    [InlineData(null, "Anna", "Anna Maria van der Merwe", "van der Merwe", ClientCategories.NaturalPerson, "AM van der Merwe")]
    [InlineData(null, "AB en CD Sample", "AB en CD", "Sample", ClientCategories.NaturalPerson, "AB en CD Sample")]
    [InlineData(null, "Example Family Trust", "Example Family", "Example Family Trust", ClientCategories.Trust, "Example Family Trust")]
    [InlineData(null, "Example", null, "Example", ClientCategories.NaturalPerson, "Example")]
    public void ShortNameKeepsSurnameAndPreservesJointAndEntityNames(
        string? initials, string display, string? name, string surname, string category, string expected)
    {
        var client = new Client
        {
            Initials = initials, DisplayName = display, FullName = name,
            SurnameOrEntityName = surname, ClientCategory = category
        };

        Assert.Equal(expected, ClientNameFormatter.ShortName(client));
        Assert.Equal(display, client.DisplayName);
    }
}
