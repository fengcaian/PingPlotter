using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PingPlotter.Models;

namespace PingPlotter.Services;
public sealed class PersistenceService : IPersistenceService, IDisposable
{
    private readonly string _logDir;
    private readonly Timer _cleanupTimer;
    private readonly int _retainDays = 15;
    private readonly object _fileLock = new();

    public PersistenceService(string? logDirectory = null)
    {
        _logDir = logDirectory ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
        Directory.CreateDirectory(_logDir);

        // run cleanup once a day
        _cleanupTimer = new Timer(_ => CleanupOldLogs(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(24));
    }

    public Task AppendAsync(ProbeResult result)
    {
        var file = Path.Combine(_logDir, $"{DateTime.UtcNow:yyyy-MM-dd}.csv");
        var line = ToCsvLine(result);
        lock (_fileLock)
        {
            File.AppendAllText(file, line, Encoding.UTF8);
        }
        return Task.CompletedTask;
    }

    public Task ExportCsvAsync(string filePath, IEnumerable<ProbeResult> results)
    {
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var sw = new StreamWriter(fs, Encoding.UTF8);
        sw.WriteLine("TimestampUtc,TargetId,Host,Protocol,Ttl,RemoteIp,RttMs,Success,Details");
        foreach (var r in results)
        {
            sw.WriteLine(ToCsvLine(r, includeHeader: false));
        }
        return Task.CompletedTask;
    }

    private string ToCsvLine(ProbeResult r, bool includeHeader = false)
    {
        var ts = r.Timestamp.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);
        var host = Escape(r.RemoteIp ?? "");
        var proto = r.Protocol.ToString();
        var ttl = r.Ttl?.ToString() ?? "";
        var rtt = r.RttMs?.ToString() ?? "";
        var success = r.Success ? "1" : "0";
        var details = Escape(r.Details ?? "");
        return $"{ts},{Escape(r.TargetId)},{host},{proto},{ttl},{Escape(r.RemoteIp ?? "")},{rtt},{success},{details}{Environment.NewLine}";
    }

    private static string Escape(string s)
    {
        if (s == null) return "";
        if (s.Contains(",") || s.Contains("\"") || s.Contains("\n"))
        {
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
        return s;
    }

    private void CleanupOldLogs()
    {
        try
        {
            var files = Directory.GetFiles(_logDir, "*.csv");
            var cutoff = DateTime.UtcNow.AddDays(-_retainDays);
            foreach (var f in files)
            {
                try
                {
                    var info = new FileInfo(f);
                    if (info.CreationTimeUtc < cutoff)
                        File.Delete(f);
                }
                catch { }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        _cleanupTimer.Dispose();
    }
}