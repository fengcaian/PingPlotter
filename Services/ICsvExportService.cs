using System.Collections.Generic;
using System.Threading.Tasks;
using PingPlotter.Models;

namespace PingPlotter.Services;
public interface ICsvExportService
{
    Task ExportAsync(string filePath, IEnumerable<ProbeResult> results);
}