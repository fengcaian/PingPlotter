using System.Collections.Generic;
using System.Threading.Tasks;
using PingPlotter.Models;

namespace PingPlotter.Services;
public sealed class CsvExportService : ICsvExportService
{
    private readonly IPersistenceService _persistence;
    public CsvExportService(IPersistenceService persistence) => _persistence = persistence;
    public Task ExportAsync(string filePath, IEnumerable<ProbeResult> results) => _persistence.ExportCsvAsync(filePath, results);
}