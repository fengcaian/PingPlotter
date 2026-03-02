using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using PingPlotter.Models;

namespace PingPlotter.Services;
public interface IPersistenceService : IDisposable
{
    Task AppendAsync(ProbeResult result);
    Task ExportCsvAsync(string filePath, IEnumerable<ProbeResult> results);
}