using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;

namespace PingPlotter.Models;

public partial class HopInfo : ObservableObject
{
    [ObservableProperty]
    private int _ttl;

    [ObservableProperty]
    private string _ip = "*";

    [ObservableProperty]
    private string _hostname = "";

    [ObservableProperty]
    private double _avgRtt;

    [ObservableProperty]
    private double _minRtt;

    [ObservableProperty]
    private double _curRtt;

    [ObservableProperty]
    private double _lossPercent;

    // 用于 sparkline 的历史数据
    public ObservableCollection<double> RttHistory { get; } = new();

    // 用于丢包率图表
    public ObservableCollection<double> LossHistory { get; } = new();

    // 统计数据
    public int TotalProbes { get; set; }
    public int LostProbes { get; set; }
    public double SumRtt { get; set; }
    public double MinRttValue { get; set; } = double.MaxValue;
}