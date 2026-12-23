using System.Text.RegularExpressions;
using ContosoErpODataApi.Models;
using ContosoErpODataApi.Services;
using Microsoft.Data.Sqlite;

namespace ContosoErpODataApi.Tests;

/// <summary>
/// Stands in for the Azure SQL database: runs the WHERE clause of the service on an SQLite table.
/// Like the real database, it ignores capitals and reads [...] in a LIKE pattern as a set of characters.
/// </summary>
internal sealed class FakeErpDatabase(IReadOnlyCollection<VendorMaster> vendors) : ISqlDataService
{
    public Task<List<VendorMaster>> GetVendorsAsync(ParsedFilter? filter, int? top, int? skip) =>
        Task.FromResult(Find(filter).Skip(skip ?? 0).Take(top ?? int.MaxValue).ToList());

    public Task<VendorMaster?> GetVendorByIdAsync(int id) => Task.FromResult(vendors.SingleOrDefault(vendor => vendor.vendor_id == id));

    public Task<int> GetCountAsync(ParsedFilter? filter) => Task.FromResult(Find(filter).Count);

    private List<VendorMaster> Find(ParsedFilter? filter)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        connection.CreateFunction<string, string?, string, bool?>("like", (pattern, text, _) => text is null ? null : Like(pattern, text));

        var columns = typeof(VendorMaster).GetProperties();
        Command(connection, $"CREATE TABLE ERP_VendorMaster ({string.Join(", ", columns.Select(column =>
            column.Name + (column.PropertyType == typeof(string) ? " TEXT COLLATE NOCASE" : " NUMERIC")))})").ExecuteNonQuery();

        foreach (var vendor in vendors)
        {
            Command(connection, $"INSERT INTO ERP_VendorMaster VALUES ({string.Join(", ", columns.Select(column => "@" + column.Name))})",
                columns.Select(column => ("@" + column.Name, column.GetValue(vendor)))).ExecuteNonQuery();
        }

        var where = string.IsNullOrEmpty(filter?.WhereClause) ? "" : " WHERE " + filter.WhereClause;
        using var reader = Command(connection, "SELECT vendor_id FROM ERP_VendorMaster" + where + " ORDER BY vendor_id",
            filter?.Parameters.Select(parameter => (parameter.ParameterName, (object?)parameter.Value))).ExecuteReader();

        var found = new List<VendorMaster>();
        while (reader.Read())
        {
            found.Add(vendors.Single(vendor => vendor.vendor_id == reader.GetInt32(0)));
        }
        return found;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, IEnumerable<(string Name, object? Value)>? parameters = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters ?? [])
        {
            // SQLite compares dates as text
            command.Parameters.AddWithValue(name, value is DateTimeOffset date ? date.ToUniversalTime() : value ?? DBNull.Value);
        }
        return command;
    }

    private static bool Like(string pattern, string text)
    {
        var regex = Regex.Replace(pattern, @"\\(?<literal>.)|\[[^]]+]|.", part => part.Value switch
        {
            "%" => ".*",
            "_" => ".",
            ['[', _, ..] => part.Value,
            _ => Regex.Escape(part.Groups["literal"].Success ? part.Groups["literal"].Value : part.Value)
        });
        return Regex.IsMatch(text, $"^{regex}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
