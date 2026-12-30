using FlightRadarScreensaver.Models;
using FlightRadarScreensaver.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace FlightRadarScreensaver.Views;

public partial class ScreensaverWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly OpenSkyService _openSkyService;
    private readonly FlightRouteService _routeService;
    private readonly ScreensaverCommandLine _cmdLine;

    private readonly DispatcherTimer _updateTimer;
    private readonly DispatcherTimer _hideInfoTimer;
    private readonly DispatcherTimer _loadTimeoutTimer;
    private readonly TimeSpan _baseUpdateInterval;
    private List<FlightData>? _lastFlights;

    private sealed class CachedFlights
    {
        public DateTime SavedAtUtc { get; set; }
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public int Zoom { get; set; }
        public List<FlightData> Flights { get; set; } = new();
    }

    private static readonly string FlightsCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FlightRadarScreensaver", "flights-cache.json");

    // Опрос позиции курсора и системного времени последнего ввода: WebView2 —
    // отдельное HWND и перехватывает клавиатуру/мышь, поэтому события WPF
    // до окна не доходят. GetLastInputInfo ловит любой ввод (клавиша, клик,
    // движение) на уровне сессии, GetCursorPos остаётся запасным вариантом.
    private readonly DispatcherTimer _cursorTimer;
    private bool _cursorPrimed;
    private bool _lastInputPrimed;
    private uint _lastInputTick;
    private bool _mouseSeen;
    private Point _lastMousePoint;
    private int _cursorX, _cursorY;

    private CancellationTokenSource? _flightCts;

    private bool _closing;

    private bool IsRealPreview =>
        _cmdLine.CurrentMode == ScreensaverCommandLine.Mode.Preview
        && _cmdLine.PreviewWindowHandle != IntPtr.Zero
        && !_cmdLine.IsTestPreview;

    public ScreensaverWindow(SettingsService settingsService, OpenSkyService openSkyService,
                             FlightRouteService routeService, ScreensaverCommandLine cmdLine)
    {
        InitializeComponent();

        _settingsService = settingsService;
        _openSkyService = openSkyService;
        _routeService = routeService;
        _cmdLine = cmdLine;

        _baseUpdateInterval = TimeSpan.FromSeconds(
            Math.Max(5, _settingsService.Current.UpdateIntervalSeconds));
        _updateTimer = new DispatcherTimer { Interval = _baseUpdateInterval };
        _updateTimer.Tick += async (_, _) => await UpdateFlightsAsync();

        _hideInfoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _hideInfoTimer.Tick += (_, _) =>
        {
            InfoPanel.Visibility = Visibility.Collapsed;
            _hideInfoTimer.Stop();
        };

        // Если карта не сообщила о готовности — снимаем оверлей, чтобы не остаться чёрным.
        _loadTimeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _loadTimeoutTimer.Tick += (_, _) => RevealMap("таймаут загрузки карты");

        _cursorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _cursorTimer.Tick += (_, _) =>
        {
            try
            {
                CheckCursorMovement();
            }
            catch (Exception ex)
            {
                // Ошибка в опросе курсора не должна ронять заставку
                System.Diagnostics.Debug.WriteLine("CheckCursorMovement: " + ex);
            }
        };

        var appIcon = App.LoadAppIcon();
        if (appIcon != null) Icon = appIcon;

        // Ввод подключаем в коде с handledEventsToo: WebView2 — HWND-элемент,
        // он помечает события мыши/клавиатуры как обработанные, поэтому
        // обычные подписки из XAML их не видят.
        AddHandler(System.Windows.Input.Keyboard.KeyDownEvent,
            new System.Windows.Input.KeyEventHandler(Window_KeyDown), handledEventsToo: true);
        AddHandler(System.Windows.Input.Mouse.MouseMoveEvent,
            new System.Windows.Input.MouseEventHandler(Window_MouseMove), handledEventsToo: true);
        AddHandler(System.Windows.Input.Mouse.PreviewMouseDownEvent,
            new System.Windows.Input.MouseButtonEventHandler(Window_MouseDown), handledEventsToo: true);

        ConfigureWindowMode();
        Loaded += async (_, _) => await OnLoadedAsync();
        Closing += (_, _) => _closing = true;
        Closed += OnWindowClosed;
    }

    private void ConfigureWindowMode()
    {
        if (IsRealPreview)
        {
            // Встраиваемся в окно предпросмотра «Параметров экранной заставки».
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
            ResizeMode = ResizeMode.NoResize;
            Topmost = false;
            Cursor = Cursors.Arrow;
            InfoPanel.Visibility = Visibility.Collapsed;
            _hideInfoTimer.Stop();

            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            var parent = _cmdLine.PreviewWindowHandle;
            SetParent(helper.Handle, parent);
            SetWindowPos(helper.Handle, IntPtr.Zero, 0, 0, 0, 0,
                SetWindowPosFlags.SWP_NOSIZE | SetWindowPosFlags.SWP_NOZORDER |
                SetWindowPosFlags.SWP_NOACTIVATE | SetWindowPosFlags.SWP_SHOWWINDOW);
            return;
        }

        if (_cmdLine.IsTestPreview)
        {
            // Кнопка «Проверить» в настройках. Обычная рамка окна, чтобы были заголовок и крестик.
            Title = "Предпросмотр — FlightRadar Screensaver";
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = WindowState.Normal;
            Width = 1100;
            Height = 680;
            ResizeMode = ResizeMode.CanResize;
            Topmost = false;
            Cursor = Cursors.Arrow;
            ShowInTaskbar = false;
            _hideInfoTimer.Stop();

            // Закрываем, когда курсор уходит за окно
            _cursorTimer.Start();
            return;
        }

        // Обычный полноэкранный режим заставки.
        WindowState = WindowState.Maximized;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;

        // Запоминаем состояние ввода в момент старта: дальше любой новый ввод
        // (клавиша, клик или движение мыши) должен закрыть заставку.
        if (TryGetLastInputTick(out var inputTick))
        {
            _lastInputPrimed = true;
            _lastInputTick = inputTick;
        }
        if (GetCursorPos(out var initialPoint))
        {
            _cursorPrimed = true;
            _cursorX = initialPoint.X;
            _cursorY = initialPoint.Y;
        }

        _cursorTimer.Start();
    }

    /// <summary>
    /// Сверяет системное время последнего ввода и позицию курсора. Работает
    /// независимо от фокуса окна и от того, перехватил ли WebView2 ввод.
    /// </summary>
    private void CheckCursorMovement()
    {
        if (_closing) return;

        // В окне предпросмотра закрываем не на любое движение (иначе нельзя
        // навести курсор и кликнуть по самолёту), а когда курсор уведён
        // за пределы окна.
        if (_cmdLine.IsTestPreview)
        {
            if (!GetCursorPos(out var previewPoint)) return;

            if (!_cursorPrimed)
            {
                _cursorPrimed = true;
                return;
            }

            if (!IsCursorInsideWindow(previewPoint))
                ExitScreensaver("курсор уведён за окно предпросмотра");

            return;
        }

        // Любой ввод в сессии: нажатие клавиши, кнопка мыши, движение.
        if (TryGetLastInputTick(out var currentTick))
        {
            if (!_lastInputPrimed)
            {
                _lastInputPrimed = true;
                _lastInputTick = currentTick;
            }
            else if (currentTick != _lastInputTick)
            {
                ExitScreensaver("user input (keyboard/mouse)");
                return;
            }
        }

        // Запасной путь, если GetLastInputInfo недоступен.
        if (!GetCursorPos(out var p)) return;

        if (!_cursorPrimed)
        {
            _cursorPrimed = true;
            _cursorX = p.X;
            _cursorY = p.Y;
            return;
        }

        int dx = Math.Abs(p.X - _cursorX);
        int dy = Math.Abs(p.Y - _cursorY);

        if (dx > 2 || dy > 2)
        {
            _cursorX = p.X;
            _cursorY = p.Y;
            ExitScreensaver($"mouse moved ({dx},{dy})");
        }
    }

    /// <summary>Находится ли точка экрана внутри окна (с небольшим запасом).</summary>
    private bool IsCursorInsideWindow(POINT point)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return true;

        const int margin = 8;
        return point.X >= r.Left - margin && point.X <= r.Right + margin
            && point.Y >= r.Top - margin && point.Y <= r.Bottom + margin;
    }

    private async Task OnLoadedAsync()
    {
        if (_closing) return;

        if (_cmdLine.City != null || _cmdLine.Latitude.HasValue
            || _cmdLine.Longitude.HasValue || _cmdLine.Zoom.HasValue)
        {
            _settingsService.UpdateFromCommandLine(_cmdLine.City, _cmdLine.Latitude,
                _cmdLine.Longitude, _cmdLine.Zoom);
        }

        var settings = _settingsService.Current;
        _updateTimer.Interval = TimeSpan.FromSeconds(settings.UpdateIntervalSeconds);

        var webProfile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlightRadarScreensaver", "WebView2");

        try
        {
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: webProfile);

            // E_ABORT возникает, когда профилем WebView2 ещё владеет другой
            // экземпляр (например, предыдущий процесс не успел завершиться).
            // Без повторов заставка остаётся без карты.
            Exception? lastError = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await WebView.EnsureCoreWebView2Async(env);
                    lastError = null;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    App.Log($"EnsureCoreWebView2Async attempt {attempt} failed: {ex.GetBaseException().Message}");
                    if (_closing) return;
                    await Task.Delay(1200 * attempt);
                }
            }

            if (lastError != null) throw lastError;

            var core = WebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;

            // Политика тайловых провайдеров требует, чтобы приложение себя идентифицировало.
            core.Settings.UserAgent =
                "FlightRadarScreensaver/1.0 (Windows screensaver; OpenSky Network client)";
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.WebMessageReceived += OnWebMessageReceived;

            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess)
                {
                    App.Log($"NavigationCompleted FAILED: {e.WebErrorStatus}");
                    return;
                }

                App.Log("map.html loaded -> sending init to page");
                PostInitToPage();
                _ = LogPageDiagnosticsAsync();
            };

            var mapFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WebAssets", "map.html");
            if (File.Exists(mapFile))
            {
                core.Navigate(new Uri(mapFile).AbsoluteUri);
                _loadTimeoutTimer.Start();
            }
            else
            {
                App.Log("WebAssets/map.html NOT FOUND at " + mapFile);
                LoadingText.Text = "Файл карты не найден:\n" + mapFile;
                RevealMap("map.html отсутствует");
            }
        }
        catch (Exception ex)
        {
            App.Log("WebView2 init FAILED: " + ex);
            LoadingText.Text = "Не удалось запустить WebView2.\n" + ex.GetBaseException().Message;
            RevealMap("WebView2 недоступен");
        }
    }

    /// <summary>
    /// Отправляет странице стартовые параметры карты. Без этого map.html
    /// не построит карту и не пришлёт mapReady.
    /// </summary>
    private void PostInitToPage()
    {
        if (_closing) return;

        var s = _settingsService.Current;
        var payload = new
        {
            type = "init",
            lat = s.Latitude,
            lon = s.Longitude,
            zoom = s.Zoom,
            mapStyle = s.MapStyle,
            showLabels = s.ShowLabels,
            showTrails = s.ShowTrails
        };

        try
        {
            WebView.CoreWebView2?.PostWebMessageAsJson(JsonConvert.SerializeObject(payload));
        }
        catch (Exception ex)
        {
            App.Log("PostInitToPage failed: " + ex.Message);
        }
    }

    /// <summary>Разовая диагностика окружения страницы — пишется в crash-лог.</summary>
private async Task LogPageDiagnosticsAsync()
    {
        try
        {
            const string js = "JSON.stringify({"
                + "hasWebview: !!(window.chrome && window.chrome.webview),"
                + "leaflet: typeof L,"
                + "ready: document.readyState,"
                + "hasMapVar: (typeof map !== 'undefined' && map !== null),"
                + "scripts: document.scripts.length"
                + "})";

            var result = await WebView.CoreWebView2!.ExecuteScriptAsync(js);
            App.Log("page diagnostics: " + result);
        }
        catch (Exception ex)
        {
            App.Log("page diagnostics failed: " + ex.Message);
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            // Страница может прислать как объект, так и JSON-строку внутри —
            // в зависимости от способа вызова postMessage. Разбираем оба случая.
            var token = JToken.Parse(e.WebMessageAsJson);
            if (token.Type == JTokenType.String)
                token = JToken.Parse(token.Value<string>() ?? "{}");

            if (token is not JObject obj) return;

            var type = obj["type"]?.Value<string>();

            if (type == "error")
                App.Log("page JS error: " + obj["message"]?.Value<string>());
            else if (type == "tilesOk")
                App.Log("map tiles loading OK");
            else if (type == "diag")
                App.Log("canvas diag: " + obj["info"]?.Value<string>());
            else if (type == "mapReady")
            {
                App.Log("mapReady received from page");
                Dispatcher.Invoke(() => RevealMap("mapReady"));
            }
            else if (type == "requestRoute")
            {
                var icao24 = obj["icao24"]?.Value<string>() ?? "";
                var callsign = obj["callsign"]?.Value<string>() ?? "";
                _ = HandleRouteRequestAsync(icao24, callsign);
            }
            else if (type == "requestTrack")
            {
                var icao24 = obj["icao24"]?.Value<string>() ?? "";
                _ = HandleTrackRequestAsync(icao24);
            }
        }
        catch (Exception ex)
        {
            App.Log("WebMessage parse error: " + ex.Message);
        }
    }

    private async Task HandleRouteRequestAsync(string icao24, string callsign)
    {
        if (_closing) return;

        try
        {
            var route = await _routeService.GetRouteAsync(callsign, icao24);
            if (_closing) return;

            PostToPage(new
            {
                type = "routeInfo",
                icao24,
                callsign,
                found = route.Found,
                airline = route.Airline,
                callsignIata = route.CallsignIata,
                error = route.Error,
                origin = ToPayload(route.Origin),
                destination = ToPayload(route.Destination)
            });
        }
        catch (Exception ex)
        {
            App.Log("Route request FAILED: " + ex.Message);
            PostToPage(new
            {
                type = "routeInfo",
                icao24,
                callsign,
                found = false,
                error = "Не удалось получить маршрут"
            });
        }
    }

    private static object? ToPayload(AirportInfo? airport)
    {
        if (airport == null) return null;

        return new
        {
            iata = airport.Iata,
            icao = airport.Icao,
            name = airport.Name,
            city = airport.City,
            country = airport.Country,
            lat = airport.Latitude,
            lon = airport.Longitude
        };
    }

    private async Task HandleTrackRequestAsync(string icao24)
    {
        if (_closing) return;

        try
        {
            var points = await _openSkyService.GetTrackAsync(icao24);
            if (_closing) return;

            PostToPage(new
            {
                type = "trackInfo",
                icao24,
                points = points.Select(p => new object?[]
                {
                    p.Time, p.Latitude, p.Longitude, p.Altitude, p.TrueTrack, p.OnGround
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            App.Log("Track request FAILED: " + ex.Message);
            PostToPage(new
            {
                type = "trackInfo",
                icao24,
                points = Array.Empty<object>()
            });
        }
    }

    private void PostToPage(object payload)
    {
        if (_closing) return;

        Dispatcher.Invoke(() =>
        {
            if (_closing) return;
            try
            {
                WebView.CoreWebView2?.PostWebMessageAsJson(JsonConvert.SerializeObject(payload));
            }
            catch (Exception ex)
            {
                App.Log("PostWebMessageAsJson FAILED: " + ex.Message);
            }
        });
    }

    /// <summary>Снимает экран загрузки и стартует опрос данных.</summary>
    private void RevealMap(string reason)
    {
        if (_closing) return;
        _loadTimeoutTimer.Stop();

        LoadingOverlay.Visibility = Visibility.Collapsed;

        if (IsRealPreview) return; // в превью панель не нужна

        if (!_cmdLine.IsTestPreview)
            ShowInfoPanel();
        else
            InfoPanel.Visibility = Visibility.Collapsed;

        if (!_updateTimer.IsEnabled)
        {
            var s = _settingsService.Current;
            _lastFlights = LoadCachedFlights(s.Latitude, s.Longitude, s.Zoom);
            if (_lastFlights is { Count: > 0 })
            {
                PostFlightsToPage(_lastFlights);
                if (!_cmdLine.IsTestPreview)
                {
                    InfoCount.Text = $"Показаны последние данные: {_lastFlights.Count}";
                    InfoUpdated.Text = "Обновление данных…";
                }
            }

            _updateTimer.Start();
            _ = UpdateFlightsAsync();
        }

        App.Log($"Map revealed ({reason}); flight polling started");
    }

    private void ShowInfoPanel()
    {
        var s = _settingsService.Current;
        InfoCity.Text = string.IsNullOrWhiteSpace(s.CityName) ? "Произвольные координаты" : s.CityName;
        InfoCoords.Text = $"{s.Latitude:F4}°, {s.Longitude:F4}°  ·  Zoom {s.Zoom}";
        InfoCount.Text = "Загрузка данных…";
        InfoUpdated.Text = DateTime.Now.ToString("HH:mm:ss");
        InfoPanel.Visibility = Visibility.Visible;
        _hideInfoTimer.Stop();
        _hideInfoTimer.Start();
    }

    private void PostFlightsToPage(List<FlightData> flights)
    {
        if (_closing) return;

        var payload = new
        {
            type = "updateFlights",
            flights = flights.Select(f => new
            {
                icao24 = f.Icao24,
                callsign = f.DisplayCallsign,
                lat = f.Latitude,
                lon = f.Longitude,
                altitude = f.BaroAltitude,
                velocity = f.Velocity,
                track = f.TrueTrack,
                verticalRate = f.VerticalRate,
                onGround = f.OnGround,
                originCountry = f.OriginCountry
            }).ToList()
        };

        Dispatcher.Invoke(() =>
        {
            if (_closing) return;
            try
            {
                WebView.CoreWebView2?.PostWebMessageAsJson(JsonConvert.SerializeObject(payload));
            }
            catch (Exception ex)
            {
                App.Log("PostWebMessageAsJson FAILED: " + ex.Message);
            }
        });
    }

    private static List<FlightData>? LoadCachedFlights(double lat, double lon, int zoom)
    {
        try
        {
            if (!File.Exists(FlightsCachePath)) return null;

            var cached = JsonConvert.DeserializeObject<CachedFlights>(File.ReadAllText(FlightsCachePath));
            if (cached?.Flights == null || cached.Flights.Count == 0) return null;
            if (Math.Abs(cached.Latitude - lat) > 0.01
                || Math.Abs(cached.Longitude - lon) > 0.01
                || cached.Zoom != zoom)
                return null;
            if (DateTime.UtcNow - cached.SavedAtUtc > TimeSpan.FromHours(24)) return null;

            App.Log($"Flights cache loaded: {cached.Flights.Count} aircraft, saved {cached.SavedAtUtc:HH:mm:ss} UTC");
            return cached.Flights;
        }
        catch (Exception ex)
        {
            App.Log("Flights cache load failed: " + ex.Message);
            return null;
        }
    }

    private static void SaveCachedFlights(List<FlightData> flights, double lat, double lon, int zoom)
    {
        try
        {
            if (flights.Count == 0) return;

            var dir = Path.GetDirectoryName(FlightsCachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var cached = new CachedFlights
            {
                SavedAtUtc = DateTime.UtcNow,
                Latitude = lat,
                Longitude = lon,
                Zoom = zoom,
                Flights = flights
            };
            File.WriteAllText(FlightsCachePath, JsonConvert.SerializeObject(cached));
        }
        catch (Exception ex)
        {
            App.Log("Flights cache save failed: " + ex.Message);
        }
    }

    private async Task UpdateFlightsAsync()
    {
        if (_closing) return;

        var s = _settingsService.Current;
        _flightCts?.Cancel();
        _flightCts = new CancellationTokenSource();
        var token = _flightCts.Token;

        try
        {
            var result = await _openSkyService.GetFlightsAsync(
                s.Latitude, s.Longitude, s.Zoom, token);

            if (_closing || token.IsCancellationRequested) return;

            if (result.Success)
            {
                var flights = result.Flights;
                _lastFlights = flights;
                _updateTimer.Interval = _baseUpdateInterval;
                SaveCachedFlights(flights, s.Latitude, s.Longitude, s.Zoom);
                App.Log($"OpenSky: {flights.Count} aircraft in view (zoom {s.Zoom})");
                PostFlightsToPage(flights);

                if (!_cmdLine.IsTestPreview)
                {
                    Dispatcher.Invoke(() =>
                    {
                        InfoCount.Text = $"Самолётов в зоне: {flights.Count}";
                        InfoUpdated.Text = $"Обновлено: {DateTime.Now:HH:mm:ss}";
                    });
                }
                return;
            }

            App.Log("OpenSky update failed: " + result.Error + (result.RateLimited ? " (rate limited)" : ""));

            // Не очищаем карту при ошибке: оставляем последние успешные данные,
            // а при первом запуске — кэш с диска или запасной источник adsb.lol.
            var kept = _lastFlights ?? LoadCachedFlights(s.Latitude, s.Longitude, s.Zoom);
            if (kept != null && _lastFlights == null)
            {
                _lastFlights = kept;
                PostFlightsToPage(kept);
            }

            if (kept == null)
            {
                var fallback = await _openSkyService.GetFallbackFlightsAsync(
                    s.Latitude, s.Longitude, s.Zoom, token);
                if (_closing || token.IsCancellationRequested) return;

                if (fallback.Count > 0)
                {
                    kept = fallback;
                    _lastFlights = kept;
                    SaveCachedFlights(kept, s.Latitude, s.Longitude, s.Zoom);
                    PostFlightsToPage(kept);
                }
            }

            var nextInterval = result.RateLimited
                ? TimeSpan.FromMinutes(10)
                : TimeSpan.FromSeconds(Math.Min(300, Math.Max(30, _updateTimer.Interval.TotalSeconds * 2)));
            _updateTimer.Interval = nextInterval;
            App.Log($"OpenSky: next attempt in {nextInterval.TotalSeconds:F0}s");

            if (!_cmdLine.IsTestPreview)
            {
                Dispatcher.Invoke(() =>
                {
                    if (kept != null && kept.Count > 0)
                    {
                        InfoCount.Text = result.RateLimited
                            ? $"OpenSky: лимит запросов — показаны последние данные ({kept.Count})"
                            : $"OpenSky недоступен — показаны последние данные ({kept.Count})";
                        InfoUpdated.Text = $"Обновлено: {DateTime.Now:HH:mm:ss}";
                    }
                    else
                    {
                        InfoCount.Text = result.RateLimited ? "OpenSky: лимит запросов" : "Ошибка получения данных";
                        InfoUpdated.Text = DateTime.Now.ToString("HH:mm:ss");
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            App.Log("Flight update cancelled");
        }
        catch (Exception ex)
        {
            App.Log("Flight update FAILED: " + ex.Message);
            if (!_cmdLine.IsTestPreview)
            {
                Dispatcher.Invoke(() =>
                {
                    InfoCount.Text = "Ошибка получения данных";
                    InfoUpdated.Text = DateTime.Now.ToString("HH:mm:ss");
                });
            }
        }
    }

    // ── Выход из заставки ─────────────────────────────────────────────
    /// <summary>
    /// Полное завершение приложения. Раньше здесь вызывался только Close():
    /// окно закрывалось, но процесс с живым WebView2 оставался на экране
    /// безоконным «осколком» вместо выхода.
    /// </summary>
    private void ExitScreensaver(string reason)
    {
        if (_closing) return;

        App.Log("EXIT: " + reason);
        _closing = true;

        _cursorTimer.Stop();
        _updateTimer.Stop();
        _hideInfoTimer.Stop();
        _loadTimeoutTimer.Stop();

        try { _flightCts?.Cancel(); } catch { }
        try { _flightCts?.Dispose(); } catch { }

        // Освобождаем HWND WebView2 — иначе он удерживает процесс
        try { WebView.Dispose(); } catch { }

        // Сторож: WebView2 держит дочерние процессы браузера, и Shutdown()
        // не всегда завершает приложение. Через пару секунд выходим жёстко.
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(2500);
            Environment.Exit(0);
        })
        { IsBackground = true, Name = "ExitWatchdog" };
        watchdog.Start();

        try
        {
            Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            App.Log("Shutdown failed: " + ex.Message);
            Environment.Exit(0);
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (_closing) return;

        // В окне предпросмотра ввод игнорируем: этот режим запускает Windows
        // из «Параметров экранной заставки». Иначе Esc закрывает наш процесс,
        // а диалог тут же запускает его заново с /p — выглядит как «не выходит».
        if (IsRealPreview) return;

        if (_cmdLine.IsTestPreview)
        {
            if (e.Key == Key.Escape)
                ExitScreensaver("Esc в окне предпросмотра");
            return;
        }

        var isModifier = e.Key is Key.LeftShift or Key.RightShift
            or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin or Key.System;

        if (!isModifier)
            ExitScreensaver($"key {e.Key}");
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        // Основной способ отловить мышь — опрос GetCursorPos.
        // Это событие срабатывает не всегда (ввод перехватывает WebView2),
        // поэтому служит запасным вариантом.
        if (IsRealPreview || _cmdLine.IsTestPreview) return;

        if (!_mouseSeen)
        {
            _mouseSeen = true;
            _lastMousePoint = e.GetPosition(this);
            return;
        }

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _lastMousePoint.X) > 2 || Math.Abs(pos.Y - _lastMousePoint.Y) > 2)
            ExitScreensaver("mouse move event");
    }

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_cmdLine.IsTestPreview || IsRealPreview) return;

        ExitScreensaver($"mouse down ({e.ChangedButton})");
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        App.Log("Window closed");
        _cursorTimer.Stop();
        _updateTimer.Stop();
        _hideInfoTimer.Stop();
        _loadTimeoutTimer.Stop();

        if (Application.Current != null)
            Application.Current.Shutdown();
    }

    // ── WinAPI для встраивания в окно предпросмотра ──────────────────
    [Flags]
    private enum SetWindowPosFlags : uint
    {
        SWP_NOSIZE = 0x0001,
        SWP_NOMOVE = 0x0002,
        SWP_NOZORDER = 0x0004,
        SWP_NOACTIVATE = 0x0010,
        SWP_SHOWWINDOW = 0x0040,
        SWP_FRAMECHANGED = 0x0020
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    private static bool TryGetLastInputTick(out uint tick)
    {
        var info = new LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO))
        };

        if (GetLastInputInfo(ref info))
        {
            tick = info.dwTime;
            return true;
        }

        tick = 0;
        return false;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, SetWindowPosFlags flags);
}