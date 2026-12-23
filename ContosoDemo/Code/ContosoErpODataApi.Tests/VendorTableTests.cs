using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.RegularExpressions;
using ContosoErpODataApi.Models;
using Xunit;

namespace ContosoErpODataApi.Tests;

public class VendorTableTests
{
    [Fact]
    public void Script_CreatesTheColumnsOfTheModel()
    {
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "create-vendor-table.sql"));

        var columns = Regex.Matches(script, @"^ +(\w+ \w+(?:\([\d, ]+\))? (?:NOT )?NULL)", RegexOptions.Multiline).Select(match => match.Groups[1].Value);

        Assert.Equal(typeof(VendorMaster).GetProperties().Select(Column), columns);
    }

    private static string Column(PropertyInfo property)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        var sqlType = type == typeof(string) ? $"NVARCHAR({property.GetCustomAttribute<MaxLengthAttribute>()!.Length})"
            : type == typeof(decimal) ? "DECIMAL(18, 2)"
            : type == typeof(DateTimeOffset) ? "DATETIME2"
            : "INT";
        var required = property.PropertyType == typeof(int) || property.IsDefined(typeof(RequiredAttribute));

        return $"{property.Name} {sqlType} {(required ? "NOT NULL" : "NULL")}";
    }
}
