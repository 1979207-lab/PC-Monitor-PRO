using LibreHardwareMonitor.Hardware;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace PCMonitorPRO;

public partial class MainWindow : Window
{
    private readonly Computer computer = new() { IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true, IsMotherboardEnabled = true, IsStorageEnabled = true, IsNetworkEnabled = true };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly ObservableCollection<DiskItem> disks = new();
    private readonly Dictionary<string, long> previousBytes = new();
    private DateTime previousNetworkTime = DateTime.UtcNow;
    private string? publicIp;
    private double? latitude, longitude;
    private bool weatherBusy;

    public MainWindow()
    {
        InitializeComponent();
        DiskList.ItemsSource = disks;
        try { computer.Open(); SensorText.Text = "Датчики оборудования подключены"; }
        catch { SensorText.Text = "Датчики недоступны — базовый режим"; }
        OsText.Text = $"Windows: {Environment.OSVersion.Version}";
        timer.Tick += (_, _) => RefreshStats();
        timer.Start();
        RefreshStats();
        _ = LoadWeatherAsync();
    }

    private void RefreshStats()
    {
        ClockText.Text = DateTime.Now.ToString("HH:mm:ss");
        try
        {
            double cpu = 0, cpuTemp = double.NaN, cpuClock = double.NaN, gpu = 0, gpuTemp = double.NaN;
            foreach (var hw in computer.Hardware)
            {
                hw.Update();
                foreach (var s in hw.Sensors)
                {
                    if (hw.HardwareType == HardwareType.Cpu)
                    {
                        if (s.SensorType == SensorType.Load && s.Name.Contains("CPU Total", StringComparison.OrdinalIgnoreCase)) cpu = s.Value ?? cpu;
                        if (s.SensorType == SensorType.Temperature && (double.IsNaN(cpuTemp) || s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))) cpuTemp = s.Value ?? cpuTemp;
                        if (s.SensorType == SensorType.Clock && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase)) cpuClock = Math.Max(double.IsNaN(cpuClock) ? 0 : cpuClock, s.Value ?? 0);
                    }
                    if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                    {
                        if (s.SensorType == SensorType.Load && s.Name.Contains("Core", StringComparison.OrdinalIgnoreCase)) gpu = s.Value ?? gpu;
                        if (s.SensorType == SensorType.Temperature && double.IsNaN(gpuTemp)) gpuTemp = s.Value ?? gpuTemp;
                    }
                }
                foreach (var sub in hw.SubHardware) sub.Update();
            }
            CpuLoad.Text = $"{cpu:0}%"; CpuBar.Value = Math.Clamp(cpu, 0, 100);
            CpuTemp.Text = $"Температура: {Fmt(cpuTemp, "°C")}";
            CpuClock.Text = $"Частота: {Fmt(cpuClock, " МГц")}";
            GpuLoad.Text = $"{gpu:0}%"; GpuBar.Value = Math.Clamp(gpu, 0, 100);
            GpuTemp.Text = $"Температура: {Fmt(gpuTemp, "°C")}";
            GpuMemory.Text = "Видеопамять: зависит от датчика GPU";
            var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            var info = new Microsoft.VisualBasic.Devices.ComputerInfo();
            ulong ramTotal = info.TotalPhysicalMemory, ramFree = info.AvailablePhysicalMemory;
            double used = ramTotal == 0 ? 0 : 100.0 * (ramTotal - ramFree) / ramTotal;
            RamLoad.Text = $"{used:0}%"; RamBar.Value = used;
            RamDetail.Text = $"Использовано: {Bytes(ramTotal - ramFree)} / {Bytes(ramTotal)}";
            RamFree.Text = $"Свободно: {Bytes(ramFree)}";
            UpdateDisks();
            var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            UptimeText.Text = $"Работает: {uptime.Days} дн. {uptime.Hours:00}:{uptime.Minutes:00}";
            UpdateNetwork();
            StatusText.Text = "МОНИТОРИНГ АКТИВЕН";
        }
        catch (Exception ex) { StatusText.Text = "Часть показателей недоступна"; SensorText.Text = ex.Message; }
    }

    private static string Fmt(double v, string suffix) => double.IsNaN(v) ? "нет данных" : $"{v:0}{suffix}";
    private static string Bytes(double b) => $"{b / 1024d / 1024 / 1024:0.0} ГБ";

    private void UpdateDisks()
    {
        disks.Clear();
        foreach (var d in DriveInfo.GetDrives().Where(x => x.IsReady && x.DriveType == DriveType.Fixed))
        {
            double total = d.TotalSize, free = d.AvailableFreeSpace, used = total <= 0 ? 0 : (total - free) * 100 / total;
            disks.Add(new DiskItem { Name = $"{d.Name}  {d.VolumeLabel}", Summary = $"{used:0}% занято", UsedPercent = used, Detail = $"Свободно {Bytes(free)} из {Bytes(total)}" });
        }
    }

    private void UpdateNetwork()
    {
        var now = DateTime.UtcNow; double seconds = Math.Max(.1, (now - previousNetworkTime).TotalSeconds);
        long rx = 0, tx = 0;
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
        {
            var s = n.GetIPv4Statistics(); rx += s.BytesReceived; tx += s.BytesSent;
        }
        if (previousBytes.TryGetValue("rx", out var oldRx))
            NetworkText.Text = $"↓ {(rx-oldRx)/seconds/1024:0.0} КБ/с   ↑ {(tx-previousBytes["tx"])/seconds/1024:0.0} КБ/с";
        previousBytes["rx"] = rx; previousBytes["tx"] = tx; previousNetworkTime = now;
        try { IpText.Text = "IP: " + NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses).FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169."))?.Address.ToString() ?? "—"; } catch { }
    }

    private async Task LoadWeatherAsync()
    {
        if (weatherBusy) return; weatherBusy = true;
        try
        {
            WeatherDesc.Text = "Определяем местоположение и загружаем прогноз...";
            using var loc = await http.GetStreamAsync("https://ipapi.co/json/");
            using var doc = await JsonDocument.ParseAsync(loc);
            var r = doc.RootElement;
            latitude = r.GetProperty("latitude").GetDouble(); longitude = r.GetProperty("longitude").GetDouble();
            var city = r.TryGetProperty("city", out var c) ? c.GetString() : "Ваш регион";
            var country = r.TryGetProperty("country_name", out var cn) ? cn.GetString() : "";
            WeatherPlace.Text = $"{city}, {country}";
            var url = $"https://api.open-meteo.com/v1/forecast?latitude={latitude}&longitude={longitude}&current=temperature_2m,relative_humidity_2m,apparent_temperature,is_day,precipitation,weather_code,wind_speed_10m&timezone=auto";
            using var forecast = await http.GetStreamAsync(url);
            using var fd = await JsonDocument.ParseAsync(forecast);
            var cur = fd.RootElement.GetProperty("current");
            WeatherTemp.Text = $"{cur.GetProperty("temperature_2m").GetDouble():0}°C";
            var code = cur.GetProperty("weather_code").GetInt32();
            WeatherDesc.Text = WeatherName(code) + $"  •  ощущается {cur.GetProperty("apparent_temperature").GetDouble():0}°C";
            WeatherExtra.Text = $"Влажность: {cur.GetProperty("relative_humidity_2m").GetInt32()}%  •  Ветер: {cur.GetProperty("wind_speed_10m").GetDouble():0} км/ч";
        }
        catch { WeatherDesc.Text = "Погода недоступна. Проверьте интернет."; }
        finally { weatherBusy = false; }
    }
    private static string WeatherName(int c) => c switch { 0 => "Ясно", 1 or 2 => "Переменная облачность", 3 => "Пасмурно", 45 or 48 => "Туман", 51 or 53 or 55 => "Морось", 61 or 63 or 65 => "Дождь", 71 or 73 or 75 => "Снег", 80 or 81 or 82 => "Ливень", 95 or 96 or 99 => "Гроза", _ => "Погодные условия" };
    private async void WeatherRefresh_Click(object sender, RoutedEventArgs e) => await LoadWeatherAsync();
    protected override void OnClosed(EventArgs e) { timer.Stop(); computer.Close(); http.Dispose(); base.OnClosed(e); }
}
public class DiskItem { public string Name { get; set; } = ""; public string Summary { get; set; } = ""; public double UsedPercent { get; set; } public string Detail { get; set; } = ""; }
