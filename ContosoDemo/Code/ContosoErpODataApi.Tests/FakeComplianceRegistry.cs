using ContosoErpODataApi.Models;
using ContosoErpODataApi.Services;

namespace ContosoErpODataApi.Tests;

/// <summary>The compliance registry with the rows of the test instead of the fixed demo list.</summary>
internal sealed class FakeComplianceRegistry(IReadOnlyCollection<ComplianceRegistry> records) : IComplianceDataService
{
    public Task<List<ComplianceRegistry>> GetComplianceRecordsAsync(Func<ComplianceRegistry, bool>? filter, int? top, int? skip) =>
        Task.FromResult(Find(filter).Skip(skip ?? 0).Take(top ?? int.MaxValue).ToList());

    public Task<ComplianceRegistry?> GetComplianceByIdAsync(int id) => Task.FromResult(records.SingleOrDefault(record => record.registry_id == id));

    public Task<int> GetCountAsync(Func<ComplianceRegistry, bool>? filter) => Task.FromResult(Find(filter).Count());

    private IEnumerable<ComplianceRegistry> Find(Func<ComplianceRegistry, bool>? filter) => filter is null ? records : records.Where(filter);
}
