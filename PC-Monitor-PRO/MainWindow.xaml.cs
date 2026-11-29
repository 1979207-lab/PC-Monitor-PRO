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
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace PCMonitorPRO;

public partial class MainWindow : Window
{
    private readonly Computer computer = new() { IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true, IsMotherboardEnabled = true, IsStorageEnabled = true, IsNetworkEnabled = true };
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly ObservableCollection<DiskItem> disks = new();
    private readonly ObservableCollection<ProcessItem> processItems = new();
    private readonly ObservableCollection<string> sensorItems = new();
    private readonly ObservableCollection<string> alertItems = new();
    private readonly Dictionary<string, DateTime> alertTimes = new();
    private readonly Dictionary<string, long> previousBytes = new();
    private DateTime previousNetworkTime = DateTime.UtcNow;
    private string? publicIp;
    private double? latitude, longitude;
    private bool weatherBusy;
    private string city = "Барнаул";
    private Forms.NotifyIcon? tray;
    private bool allowExit;
    private DateTime lastAlert = DateTime.MinValue;
    private readonly string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCMonitorPRO", "settings.json");
    private double cpuTemperature = double.NaN, gpuTemperature = double.NaN;

    public MainWindow()
    {
        InitializeComponent();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PC-Monitor-PRO/1.0 (Windows desktop app)");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        DiskList.ItemsSource = disks;
        ProcessList.ItemsSource = processItems;
        SensorList.ItemsSource = sensorItems;
        AlertList.ItemsSource = alertItems;
        LoadSettings();
        CityBox.Text = city;
        Topmost = TopCheck.IsChecked == true;
        InitTray();
        try { computer.Open(); SensorText.Text = "Датчики оборудования подключены"; }
        catch { SensorText.Text = "Датчики недоступны — базовый режим"; }
        OsText.Text = $"Windows: {Environment.OSVersion.Version}";
        timer.Tick += (_, _) => RefreshStats();
        timer.Start();
        RefreshStats();
        _ = LoadWeatherAsync();
        UpdateStartupState();
    }

    private void RefreshStats()
    {
        ClockText.Text = DateTime.Now.ToString("HH:mm:ss");
        try
        {
            double cpu = 0, cpuTemp = double.NaN, cpuClock = double.NaN, gpu = 0, gpuTemp = double.NaN;
            sensorItems.Clear();
            foreach (var hw in computer.Hardware)
            {
                hw.Update();
                foreach (var s in hw.Sensors)
                {
                    if (s.Value is not null && s.SensorType is SensorType.Temperature or SensorType.Fan or SensorType.Voltage or SensorType.Clock or SensorType.Power or SensorType.Load or SensorType.Level)
                    {
                        if (sensorItems.Count < 40) sensorItems.Add($"{hw.Name} • {s.Name}: {s.Value:0.0} {s.SensorType}");
                    }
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
                foreach (var sub in hw.SubHardware) { sub.Update(); foreach (var ss in sub.Sensors) if (ss.Value is not null && ss.SensorType is SensorType.Temperature or SensorType.Fan or SensorType.Voltage or SensorType.Clock or SensorType.Power or SensorType.Load or SensorType.Level) { if (sensorItems.Count < 40) sensorItems.Add($"{sub.Name} • {ss.Name}: {ss.Value:0.0} {ss.SensorType}"); } }
            }
            cpuTemperature = cpuTemp; gpuTemperature = gpuTemp;
            CpuLoad.Text = $"{cpu:0}%"; CpuBar.Value = Math.Clamp(cpu, 0, 100);
            CpuTemp.Text = $"Температура: {Fmt(cpuTemp, "°C")}";
            CpuClock.Text = $"Частота: {Fmt(cpuClock, " МГц")}";
            GpuLoad.Text = $"{gpu:0}%"; GpuBar.Value = Math.Clamp(gpu, 0, 100);
            GpuTemp.Text = $"Температура: {Fmt(gpuTemp, "°C")}";
            var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            var info = new Microsoft.VisualBasic.Devices.ComputerInfo();
            ulong ramTotal = info.TotalPhysicalMemory, ramFree = info.AvailablePhysicalMemory;
            double used = ramTotal == 0 ? 0 : 100.0 * (ramTotal - ramFree) / ramTotal;
            RamLoad.Text = $"{used:0}%"; RamBar.Value = used;
            RamDetail.Text = $"Использовано: {Bytes(ramTotal - ramFree)} / {Bytes(ramTotal)}";
            RamFree.Text = $"Свободно: {Bytes(ramFree)}";
            SensorSummary.Text = $"Найдено показателей: {sensorItems.Count} • данные зависят от оборудования";
            UpdateDisks();
            var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            UptimeText.Text = $"Работает: {uptime.Days} дн. {uptime.Hours:00}:{uptime.Minutes:00}";
            UpdateNetwork();
            StatusText.Text = "МОНИТОРИНГ АКТИВЕН";
            UpdateTopProcesses(cpu, used); CheckAlerts(cpu, used);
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
        if (weatherBusy) return;
        weatherBusy = true;
        WeatherDesc.Text = "Подключение к погодным сервисам...";
        try
        {
            // Основной источник — Open-Meteo. Если он недоступен в сети пользователя,
            // автоматически пробуем независимый резервный источник wttr.in.
            try
            {
                await LoadOpenMeteoAsync();
                WeatherDesc.Text += "  • Open-Meteo";
            }
            catch (Exception primaryError)
            {
                try
                {
                    await LoadWttrAsync();
                    WeatherDesc.Text += "  • резервный источник";
                }
                catch (Exception backupError)
                {
                    WeatherTemp.Text = "—°C";
                    WeatherDesc.Text = "Не удалось получить погоду ни из одного источника";
                    WeatherExtra.Text = $"Open-Meteo: {ShortError(primaryError)} | Резерв: {ShortError(backupError)}";
                }
            }
        }
        finally { weatherBusy = false; }
    }

    private async Task LoadOpenMeteoAsync()
    {
        var geoUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(city)}&count=1&language=ru&format=json";
        var geoJson = await http.GetStringAsync(geoUrl);
        using var gd = JsonDocument.Parse(geoJson);
        if (!gd.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
            throw new Exception("город не найден в геокодере");
        var place = results[0];
        double lat = place.GetProperty("latitude").GetDouble();
        double lon = place.GetProperty("longitude").GetDouble();
        string placeName = place.GetProperty("name").GetString() ?? city;
        string country = place.TryGetProperty("country", out var c) ? c.GetString() ?? "" : "";
        var url = $"https://api.open-meteo.com/v1/forecast?latitude={lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}&longitude={lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}&current=temperature_2m,relative_humidity_2m,apparent_temperature,weather_code,wind_speed_10m&timezone=auto";
        var weatherJson = await http.GetStringAsync(url);
        using var doc = JsonDocument.Parse(weatherJson);
        var cur = doc.RootElement.GetProperty("current");
        WeatherPlace.Text = string.IsNullOrWhiteSpace(country) ? placeName : $"{placeName}, {country}";
        WeatherTemp.Text = $"{cur.GetProperty("temperature_2m").GetDouble():0}°C";
        WeatherDesc.Text = WeatherName(cur.GetProperty("weather_code").GetInt32()) + $" • ощущается {cur.GetProperty("apparent_temperature").GetDouble():0}°C";
        WeatherExtra.Text = $"Влажность: {cur.GetProperty("relative_humidity_2m").GetInt32()}% • Ветер: {cur.GetProperty("wind_speed_10m").GetDouble():0} км/ч";
    }

    private async Task LoadWttrAsync()
    {
        var url = $"https://wttr.in/{Uri.EscapeDataString(city)}?format=j1";
        var json = await http.GetStringAsync(url);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var current = root.GetProperty("current_condition")[0];
        string placeName = city;
        if (root.TryGetProperty("nearest_area", out var areas) && areas.GetArrayLength() > 0)
        {
            var area = areas[0].GetProperty("areaName");
            if (area.GetArrayLength() > 0) placeName = area[0].GetProperty("value").GetString() ?? city;
        }
        string description = current.GetProperty("weatherDesc")[0].GetProperty("value").GetString() ?? "Погодные условия";
        WeatherPlace.Text = placeName;
        WeatherTemp.Text = $"{current.GetProperty("temp_C").GetString()}°C";
        WeatherDesc.Text = $"{description} • ощущается {current.GetProperty("FeelsLikeC").GetString()}°C";
        WeatherExtra.Text = $"Влажность: {current.GetProperty("humidity").GetString()}% • Ветер: {current.GetProperty("windspeedKmph").GetString()} км/ч";
    }

    private static string ShortError(Exception ex)
    {
        string message = ex is HttpRequestException ? "сетевая ошибка" :
            ex is TaskCanceledException ? "тайм-аут" : ex.Message;
        return message.Length > 65 ? message[..65] : message;
    }


    private static string WeatherName(int c) => c switch { 0 => "Ясно", 1 or 2 => "Переменная облачность", 3 => "Пасмурно", 45 or 48 => "Туман", 51 or 53 or 55 => "Морось", 61 or 63 or 65 => "Дождь", 71 or 73 or 75 => "Снег", 80 or 81 or 82 => "Ливень", 95 or 96 or 99 => "Гроза", _ => "Погодные условия" };
    private async void WeatherRefresh_Click(object sender, RoutedEventArgs e) => await LoadWeatherAsync();
    private void LoadSettings()
    {
        try { if (!File.Exists(settingsPath)) return; using var d = JsonDocument.Parse(File.ReadAllText(settingsPath));
            if (d.RootElement.TryGetProperty("city", out var v)) city = v.GetString() ?? "Барнаул";
            if (d.RootElement.TryGetProperty("topmost", out var t)) TopCheck.IsChecked = t.GetBoolean();
        } catch { city = "Барнаул"; }
    }
    private void SaveSettings()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!); File.WriteAllText(settingsPath, JsonSerializer.Serialize(new { city, topmost = TopCheck.IsChecked == true })); } catch { }
    }
    private void InitTray()
    {
        tray = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Information, Text = "PC Monitor PRO", Visible = true };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => Dispatcher.Invoke(() => { Show(); WindowState = WindowState.Normal; Activate(); }));
        menu.Items.Add("Выход", null, (_, _) => Dispatcher.Invoke(() => { allowExit = true; tray?.Dispose(); Close(); }));
        tray.ContextMenuStrip = menu; tray.DoubleClick += (_, _) => Dispatcher.Invoke(() => { Show(); WindowState = WindowState.Normal; Activate(); });
    }
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!allowExit && tray is not null) { e.Cancel = true; Hide(); TrayHint.Text = "Работает в системном трее"; return; }
        base.OnClosing(e);
    }
    private void CityApply_Click(object sender, RoutedEventArgs e) { if (string.IsNullOrWhiteSpace(CityBox.Text)) return; city = CityBox.Text.Trim(); SaveSettings(); _ = LoadWeatherAsync(); }
    private void TopCheck_Changed(object sender, RoutedEventArgs e) { Topmost = TopCheck.IsChecked == true; SaveSettings(); }
    private void StartupCheck_Changed(object sender, RoutedEventArgs e)
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (k is null) return; if (StartupCheck.IsChecked == true) k.SetValue("PCMonitorPRO", $"\"{Environment.ProcessPath}\""); else k.DeleteValue("PCMonitorPRO", false);
        } catch { AlertText.Text = "Не удалось изменить автозапуск Windows"; }
    }
    private void UpdateStartupState() { try { using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"); StartupCheck.IsChecked = k?.GetValue("PCMonitorPRO") is not null; } catch { } }
    private void UpdateTopProcesses(double cpuLoad, double ramLoad)
    {
        try
        {
            processItems.Clear();
            foreach (var p in Process.GetProcesses().OrderByDescending(p => { try { return p.WorkingSet64; } catch { return 0L; } }).Take(10))
            {
                try { processItems.Add(new ProcessItem { Id = p.Id, Name = p.ProcessName, MemoryMb = p.WorkingSet64 / 1024 / 1024, Display = $"{p.ProcessName}  •  PID {p.Id}  •  {p.WorkingSet64 / 1024 / 1024} МБ" }); } catch { }
            }
            TopProcesses.Text = $"Топ-10 по памяти • CPU {cpuLoad:0}% • RAM {ramLoad:0}%";
        }
        catch { TopProcesses.Text = "Не удалось получить список процессов"; }
    }
    private void KillProcess_Click(object sender, RoutedEventArgs e)
    {
        if (ProcessList.SelectedItem is not ProcessItem item) { System.Windows.MessageBox.Show("Сначала выбери процесс в списке.", "Диспетчер процессов", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        string[] protectedNames = ["System", "Idle", "csrss", "wininit", "services", "lsass", "smss", "winlogon"];
        if (item.Id <= 4 || item.Id == Environment.ProcessId || protectedNames.Contains(item.Name, StringComparer.OrdinalIgnoreCase))
        { System.Windows.MessageBox.Show("Этот системный процесс защищён от завершения.", "Диспетчер процессов", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (System.Windows.MessageBox.Show($"Завершить процесс {item.Name} (PID {item.Id})? Несохранённые данные программы могут быть потеряны.", "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { using var p = Process.GetProcessById(item.Id); p.Kill(entireProcessTree: true); AddAlert($"Завершён процесс: {item.Name} (PID {item.Id})", "process"); }
        catch (Exception ex) { System.Windows.MessageBox.Show($"Не удалось завершить процесс: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error); }
        UpdateTopProcesses(0, 0);
    }
    private void AddAlert(string message, string key)
    {
        if (alertTimes.TryGetValue(key, out var last) && (DateTime.Now-last).TotalMinutes < 5) return;
        alertTimes[key] = DateTime.Now;
        alertItems.Insert(0, $"{DateTime.Now:HH:mm:ss}  •  {message}");
        while (alertItems.Count > 30) alertItems.RemoveAt(alertItems.Count-1);
        AlertCount.Text = alertItems.Count.ToString();
        tray?.ShowBalloonTip(5000, "PC Monitor PRO", message, Forms.ToolTipIcon.Warning);
    }
    private void CheckAlerts(double cpuLoad, double ramLoad)
    {
        bool hotCpu = !double.IsNaN(cpuTemperature) && cpuTemperature >= 85;
        bool hotGpu = !double.IsNaN(gpuTemperature) && gpuTemperature >= 85;
        bool highCpu = cpuLoad >= 95;
        bool highRam = ramLoad >= 92;
        if (hotCpu) AddAlert($"Перегрев процессора: {cpuTemperature:0}°C", "cpu-temp");
        if (hotGpu) AddAlert($"Перегрев видеокарты: {gpuTemperature:0}°C", "gpu-temp");
        if (highCpu) AddAlert($"Высокая нагрузка CPU: {cpuLoad:0}%", "cpu-load");
        if (highRam) AddAlert($"Мало свободной оперативной памяти: занято {ramLoad:0}%", "ram");
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            if (d.AvailableFreeSpace < 10L*1024*1024*1024) AddAlert($"Мало места на {d.Name}: {Bytes(d.AvailableFreeSpace)} свободно", "disk-"+d.Name);
        AlertText.Text = hotCpu || hotGpu ? "ПЕРЕГРЕВ: проверь охлаждение" : highCpu || highRam ? "ВЫСОКАЯ НАГРУЗКА СИСТЕМЫ" : "Контроль температуры и ресурсов активен";
    }
    private void ClearAlerts_Click(object sender, RoutedEventArgs e) { alertItems.Clear(); alertTimes.Clear(); AlertCount.Text = "0"; }
    private void Shutdown_Click(object sender, RoutedEventArgs e) => SchedulePower("/s", "выключение");
    private void Restart_Click(object sender, RoutedEventArgs e) => SchedulePower("/r", "перезагрузка");
    private void SchedulePower(string mode, string label)
    {
        if (System.Windows.MessageBox.Show($"Запланировать {label} компьютера через 60 секунд?", "Управление питанием", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { Process.Start(new ProcessStartInfo("shutdown.exe", $"{mode} /t 60 /c \"PC Monitor PRO\"") { UseShellExecute = false, CreateNoWindow = true }); PowerStatus.Text = $"Запланировано: {label} через 60 секунд"; }
        catch (Exception ex) { PowerStatus.Text = "Ошибка команды питания: " + ex.Message; }
    }
    private void CancelShutdown_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("shutdown.exe", "/a") { UseShellExecute = false, CreateNoWindow = true }); PowerStatus.Text = "Запланированное выключение отменено"; }
        catch (Exception ex) { PowerStatus.Text = "Нет активной команды или ошибка: " + ex.Message; }
    }
    private void Sleep_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.MessageBox.Show("Перевести компьютер в спящий режим?", "Управление питанием", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { Forms.Application.SetSuspendState(Forms.PowerState.Suspend, false, false); }
        catch (Exception ex) { PowerStatus.Text = "Не удалось включить сон: " + ex.Message; }
    }
    protected override void OnClosed(EventArgs e) { timer.Stop(); tray?.Dispose(); computer.Close(); http.Dispose(); base.OnClosed(e); }
}
public class ProcessItem { public int Id { get; set; } public string Name { get; set; } = ""; public long MemoryMb { get; set; } public string Display { get; set; } = ""; }
public class DiskItem { public string Name { get; set; } = ""; public string Summary { get; set; } = ""; public double UsedPercent { get; set; } public string Detail { get; set; } = ""; }
