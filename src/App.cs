using System;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Linecast")]
[assembly: AssemblyDescription("Текст песен в Discord")]
[assembly: AssemblyVersion("0.0.3.0")]

namespace Linecast
{
    internal static class App
    {
        [STAThread]
        public static void Main()
        {
            bool first;
            using (var instance = new Mutex(true, @"Local\Linecast-71e2e650-5abc-455b-a9a8-808b22ab547b", out first))
            {
                if (!first)
                {
                    MessageBox.Show("Linecast уже запущен. Проверьте область уведомлений.", "Linecast");
                    return;
                }
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                var app = new Application();
                Preferences prefs;
                try { prefs = Preferences.Load(); }
                catch (Exception)
                {
                    MessageBox.Show("Не удалось прочитать настройки. Linecast откроется с исходными параметрами.", "Linecast");
                    prefs = new Preferences();
                }
                var controller = new Controller(prefs);
                app.Run(controller.View);
            }
        }
    }

    internal sealed class Controller
    {
        public readonly Window View;
        private readonly Preferences prefs;
        private readonly HttpClient http = Network.NewClient();
        private readonly LyricLibrary library;
        private readonly DispatcherTimer timer;
        private readonly Button start, signIn, demoButton;
        private readonly TextBox discordInput, clientInput;
        private readonly RadioButton account;
        private readonly CheckBox online;
        private readonly CheckBox showCover;
        private CancellationTokenSource coverLookup;
        private string coverUrl, coverMessage;
        private Brush coverBrush;
        private bool coverChanged;
        private readonly CheckBox autoStatus, allLines;
        private readonly PasswordBox sessionToken;
        private PersonalStatus personal;
        private readonly RadioButton shareDiscord;
        private string currentLine;
        private long copiedUntil;

        private readonly Brush mint, muted;
        private CancellationTokenSource login, session, lookup;
        private Forms.NotifyIcon tray;
        private Track song;
        private Lyrics lyrics;
        private Discord discord;
        private string message, refreshToken;
        private bool demo, stopping, closing, canClose;
        private long demoStart;
        private bool Running { get { return session != null; } }
        private bool LoggedIn { get { return !String.IsNullOrEmpty(refreshToken); } }
        private bool Cloud { get { return account.IsChecked == true; } }

        private T Element<T>(string name) where T : class { return (T)View.FindName(name); }
        private TextBlock Label(string name) { return Element<TextBlock>(name); }
        private Button Btn(string name) { return Element<Button>(name); }
        private void Visible(string name, bool on)
        {
            Element<UIElement>(name).Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        public Controller(Preferences prefs, Action<string> copyText = null)
        {
            this.prefs = prefs;
            library = new LyricLibrary(http);
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Window.xaml"))
                View = (Window)XamlReader.Load(stream);
            View.SourceInitialized += DarkTitle;
            View.Closing += OnClose;
            View.Height = Math.Min(View.Height, SystemParameters.WorkArea.Height);
            View.Width = Math.Min(View.Width, SystemParameters.WorkArea.Width);
            mint = (Brush)View.Resources["Mint"];
            muted = (Brush)View.Resources["Gray"];
            DrawWaves();
            start = Btn("StartButton");
            signIn = Btn("SignIn");
            demoButton = Btn("DemoButton");
            account = Element<RadioButton>("CloudMode");
            discordInput = Element<TextBox>("DiscordInput");
            clientInput = Element<TextBox>("ClientInput");
            online = Element<CheckBox>("SearchOnline");
            autoStatus = Element<CheckBox>("AutoStatus");
            allLines = Element<CheckBox>("AllLines");
            allLines.Click += (s, e) => Render();
            sessionToken = Element<PasswordBox>("SessionToken");
            autoStatus.Checked += (s, e) => Render();
            autoStatus.Unchecked += (s, e) => { sessionToken.Clear(); Render(); };
            showCover = Element<CheckBox>("ShowCover");
            showCover.IsChecked = !prefs.HideCover;
            shareDiscord = Element<RadioButton>("ShareDiscord");
            shareDiscord.IsChecked = prefs.PublishActivity;

            shareDiscord.Checked += (s, e) => { autoStatus.IsChecked = false; Render(); };
            shareDiscord.Unchecked += (s, e) => Render();
            showCover.Click += (s, e) => {
                coverChanged = true;
                ClearCover();
                if (Running && showCover.IsChecked == true && song != null) LoadCover(song, session.Token);
                Render();
            };
            Btn("CopyLine").Click += (s, e) => {
                if (String.IsNullOrWhiteSpace(currentLine) || shareDiscord.IsChecked == true) return;
                try
                {
                    if (copyText == null) Clipboard.SetText(currentLine);
                    else copyText(currentLine);
                    copiedUntil = Clock.Ms + 2500;
                    Render();
                }
                catch (ExternalException) { Info("Буфер обмена занят. Повторите копирование."); }
            };
            discordInput.Text = prefs.DiscordId ?? "";
            clientInput.Text = prefs.ClientId ?? "";
            account.IsChecked = prefs.UseAccount;
            online.IsChecked = !prefs.LocalOnly;
            try { refreshToken = prefs.Refresh(); }
            catch (Exception) { prefs.ProtectedRefresh = null; }
            Shift(0);
            start.Click += async (s, e) => {
                if (Running) await Stop();
                else if (demo) ToggleDemo();
                else Begin();
            };
            account.Checked += (s, e) => { Controls(); Render(); };
            account.Unchecked += (s, e) => { Controls(); Render(); };
            online.Click += (s, e) => Controls();
            signIn.Click += async (s, e) => await AccountAction();
            demoButton.Click += (s, e) => ToggleDemo();
            Btn("Later").Click += (s, e) => Shift(-500);
            Btn("Earlier").Click += (s, e) => Shift(500);
            Btn("Offset").Click += (s, e) => Shift(-prefs.Offset);
            Btn("TrayButton").Click += (s, e) => HideToTray();
            Btn("LrcFile").Click += (s, e) => ReadFile();
            Btn("FolderChoose").Click += (s, e) => ChooseFolder();
            Btn("FolderClear").Click += (s, e) => { prefs.LyricsFolder = null; Controls(); Save(); };
            Label("TrackLabel").MouseLeftButtonUp += (s, e) => {
                if (song != null && song.Link != null) Open(song.Link);
            };
            Btn("SpotifyPortal").Click += (s, e) => Open("https://developer.spotify.com/dashboard");
            Btn("DiscordPortal").Click += (s, e) => Open("https://discord.com/developers/applications");
            Btn("CopyUri").ToolTip = Login.Callback;
            Btn("CopyUri").Click += (s, e) => {
                try { Clipboard.SetText(Login.Callback); Label("LoginHint").Text = "Адрес скопирован в буфер обмена."; }
                catch (Exception) { Info("Укажите в Redirect URIs адрес\n" + Login.Callback); }
            };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            timer.Tick += (s, e) => Render();
            discordInput.TextChanged += (s, e) => Render();
            Controls();
            Render();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private void DarkTitle(object sender, EventArgs e)
        {
            int on = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(View).Handle, 20, ref on, 4);
        }

        private void DrawWaves()
        {
            var canvas = Element<Canvas>("Waves");
            for (int i = 0; i < 30; i++)
            {
                var curve = new StreamGeometry();
                using (var shape = curve.Open())
                {
                    shape.BeginFigure(new Point(-3, 135 + 3.9*i), false, false);
                    shape.BezierTo(new Point(130, 170 + i*6), new Point(230, 315 - i*3),
                        new Point(382, 208 - 0.6*i), true, false);
                    shape.BezierTo(new Point(480, 147 + i*3.1), new Point(490, 60 + i*4.5),
                        new Point(564, 66 + i*4), true, false);
                }
                curve.Freeze();
                canvas.Children.Add(new System.Windows.Shapes.Path {
                    Data = curve, StrokeThickness = 1, Opacity = 0.10 + 0.13 * i / 30,
                    Stroke = new SolidColorBrush(Color.FromRgb((byte)(88+i*2), (byte)(245-i*2), (byte)(181+i*2)))
                });
            }
        }

        private void Info(string text) { MessageBox.Show(View, text, "Linecast", MessageBoxButton.OK, MessageBoxImage.Information); }

        private void Open(string url)
        {
            try { Network.Open(url); }
            catch (Exception) { Info("Не удалось запустить браузер. Откройте\n" + url); }
        }

        private void Save(bool force = true)
        {
            string id = discordInput.Text.Trim();
            if (id != "" && !ValidDiscord(id)) id = prefs.DiscordId ?? "";
            string client = clientInput.Text.Trim();
            if (LoggedIn || (client != "" && !ValidClient(client))) client = prefs.ClientId ?? "";
            bool offline = online.IsChecked != true;
            bool publish = shareDiscord.IsChecked == true;
            if (!force && prefs.UseAccount == Cloud && prefs.LocalOnly == offline && prefs.PublishActivity == publish &&
                (prefs.DiscordId ?? "") == id && (prefs.ClientId ?? "") == client && !offsetChanged && !coverChanged) return;
            prefs.UseAccount = Cloud;
            prefs.LocalOnly = offline;
            prefs.PublishActivity = publish;
            prefs.HideCover = showCover.IsChecked != true;
            prefs.DiscordId = id;
            prefs.ClientId = client;
            try { prefs.Save(); }
            catch (Exception) { Info("Не удалось сохранить настройки в %LOCALAPPDATA%\\Linecast. Проверьте права на папку."); }
        }

        private static bool ValidClient(string id) { return Regex.IsMatch(id, @"\A[a-fA-F0-9]{32}\z"); }
        private static bool ValidDiscord(string id) { return Regex.IsMatch(id, @"\A[1-9][0-9]{16,19}\z"); }

        private void Controls()
        {
            bool busy = Running || stopping || demo || login != null;
            Visible("AccountBox", Cloud);
            Visible("LocalHint", !Cloud);
            Visible("AccountSetup", !LoggedIn);
            Visible("SpotifyPortal", !LoggedIn && Cloud);
            Element<FrameworkElement>("Modes").IsEnabled = !busy;
            clientInput.IsEnabled = !busy;
            discordInput.IsEnabled = !busy;
            Element<FrameworkElement>("DiscordModes").IsEnabled = !busy;
            autoStatus.IsEnabled = !busy;
            allLines.IsEnabled = !busy;
            sessionToken.IsEnabled = !busy;
            online.IsEnabled = !busy;
            showCover.IsEnabled = !stopping && login == null;
            Visible("SearchOnline", !Cloud);
            Visible("FolderBox", Cloud || online.IsChecked != true);
            bool folder = !String.IsNullOrEmpty(prefs.LyricsFolder);
            Visible("FolderClear", folder);
            Btn("FolderChoose").Content = folder ? "Изменить папку LRC" : "Выбрать папку с LRC";
            Btn("FolderChoose").ToolTip = prefs.LyricsFolder;
            Btn("FolderChoose").IsEnabled = Btn("FolderClear").IsEnabled = !busy;
            signIn.IsEnabled = !Running && !stopping && !demo;
            demoButton.IsEnabled = !Running && !stopping && login == null;
            Label("DemoText").Text = demo ? "Закрыть демо" : "Демо";
            signIn.Content = login != null ? "Отменить вход" : LoggedIn ? "Отключить Spotify" : "Войти в Spotify";
            Label("LoginHint").Text = login != null ? "Подтвердите доступ в браузере." :
                LoggedIn ? "Аккаунт Spotify подключён" : "Для Spotify Web API нужен Premium.";
            Label("Privacy").Text = Cloud ?
                "С аккаунтом используются ваши файлы «Исполнитель - Название.lrc»." :
                online.IsChecked == true ?
                "Для поиска отправляются название, исполнитель, альбом и длина трека." :
                "Автопоиск отключён. Откройте свой файл LRC во время воспроизведения.";
            start.IsEnabled = !stopping && login == null;
            start.Content = stopping ? "Остановка…" : Running ? "Остановить" : demo ? "Завершить демо" : "Запустить";
            start.Background = Running ? new SolidColorBrush(Color.FromRgb(255, 171, 160)) : mint;
        }

        private void ChooseFolder()
        {
            using (var dialog = new Forms.FolderBrowserDialog {
                Description = "Папка с файлами «Исполнитель - Название.lrc»",
                SelectedPath = prefs.LyricsFolder ?? "", ShowNewFolderButton = false
            })
            {
                if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
                prefs.LyricsFolder = dialog.SelectedPath;
                Controls();
                Save();
            }
        }

        private void Remember(string token)
        {
            prefs.SetRefresh(token);
            refreshToken = token;
            if (token == null) library.Clear();
            Save();
            Controls();
        }

        private async Task AccountAction()
        {
            if (login != null) { login.Cancel(); return; }
            if (LoggedIn)
            {
                Remember(null);
                Label("LoginHint").Text = "Аккаунт отключён. Ключ удалён с ПК.";
                return;
            }
            string id = clientInput.Text.Trim();
            if (!ValidClient(id))
            {
                Info("В Spotify Dashboard создайте приложение с доступом к Web API.\n\n" +
                    "Добавьте Redirect URI\n" + Login.Callback +
                    "\n\nВставьте Client ID из настроек приложения. Client Secret не нужен.");
                clientInput.Focus();
                return;
            }
            prefs.ClientId = id;
            login = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            Controls();
            string error = null;
            try { await new Spotify(http, id, null, Remember).Connect(login.Token); }
            catch (UserNotice notice) { error = notice.Message; }
            catch (Exception)
            {
                error = login.IsCancellationRequested ? "Вход отменён или время истекло." :
                    "Ошибка входа. Проверьте сеть, Client ID и Redirect URI.";
            }
            finally
            {
                login.Dispose();
                login = null;
                if (!closing)
                {
                    Controls();
                    if (error != null) Label("LoginHint").Text = error;
                }
            }
        }

        internal string DiscordApplicationId
        {
            get
            {
                if (shareDiscord.IsChecked != true) return "";
                return discordInput.Text.Trim();
            }
        }

        private void Begin()
        {
            string id = DiscordApplicationId;
            if (id.Length > 0 && !ValidDiscord(id))
            {
                Info("Скопируйте числовой Application ID из Discord Developer Portal → General Information. Для предпросмотра оставьте поле пустым.");
                discordInput.Focus();
                return;
            }
            if (Cloud && !LoggedIn) { Label("LoginHint").Text = "Сначала войдите в Spotify."; clientInput.Focus(); return; }
            if (autoStatus.IsChecked == true && shareDiscord.IsChecked != true)
            {
                try { personal = new PersonalStatus(sessionToken.Password.Trim()); }
                catch (ArgumentException) { Info("Проверьте токен тестового аккаунта Discord."); sessionToken.Focus(); return; }
                finally { sessionToken.Clear(); }
            }
            Save();
            session = new CancellationTokenSource();
            if (id != "") discord = new Discord(id);
            message = "Проверяю Spotify…";
            Controls();
            Render();
            timer.Start();
            Poll(session.Token);
        }

        private async void Poll(CancellationToken cancel)
        {
            bool useCloud = Cloud;
            var api = useCloud ? new Spotify(http, prefs.ClientId, refreshToken, Remember) : null;
            var desktop = useCloud ? null : new DesktopPlayer();
            while (!cancel.IsCancellationRequested)
            {
                int delay = useCloud ? 4000 : 1100;
                Track item = null;
                string error = null;
                try
                {
                    if (useCloud) item = await api.ReadAsync(cancel);
                    else
                    {
                        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                        {
                            deadline.CancelAfter(5000);
                            item = await desktop.ReadAsync(deadline.Token);
                        }
                    }
                    if (item == null || !item.Playing) delay = useCloud ? 6000 : 1700;
                }
                catch (UserNotice notice) { error = notice.Message; delay = notice.WaitSeconds * 1000; }
                catch (Exception)
                {
                    if (cancel.IsCancellationRequested) return;
                    error = useCloud ? "Нет связи со Spotify. Повтор через 8 с." :
                        "Нет доступа к плееру Windows. Попробуйте режим «Аккаунт».";
                    if (!useCloud) desktop = new DesktopPlayer();
                    delay = 8000;
                }
                if (cancel.IsCancellationRequested) return;
                message = error ?? (useCloud ? "Включите песню на любом устройстве" : "Включите песню в Spotify для Windows");
                ChangeTrack(item, cancel);
                if (useCloud && !LoggedIn)
                {
                    await Stop();
                    Label("LoginHint").Text = error ?? "Войдите в Spotify заново.";
                    return;
                }
                try { await Task.Delay(delay, cancel); }
                catch (OperationCanceledException) { return; }
            }
        }

        private void ChangeTrack(Track item, CancellationToken cancel)
        {
            bool changed = song == null || item == null || song.Key != item.Key;
            song = item;
            if (changed)
            {
                if (lookup != null) lookup.Cancel();
                lyrics = null;
                ClearCover();
                if (item != null && showCover.IsChecked == true && shareDiscord.IsChecked == true) LoadCover(item, cancel);
            }
            if (item != null && item.Playing && lyrics == null)
            {
                lyrics = new Lyrics("Поиск текста…");
                LoadLyrics(item, cancel);
            }
            Render();
        }

        private void ClearCover()
        {
            if (coverLookup != null) { coverLookup.Cancel(); coverLookup = null; }
            coverUrl = null;
            coverBrush = null;
            coverMessage = null;
        }

        private async void LoadCover(Track item, CancellationToken cancel)
        {
            var request = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            coverLookup = request;
            coverMessage = "Загружаю обложку…";
            try
            {
                string url = await CoverArt.ResolveAsync(item, http, request.Token);
                if (request.IsCancellationRequested || coverLookup != request || song == null || song.Key != item.Key) return;
                coverUrl = url;
                coverMessage = url == null ? "Обложка не найдена" : item.FromAccount ? "Обложка из Spotify" : "Обложка из Deezer";
                var bitmap = url == null ? null : await CoverImageLoader.LoadAsync(url, http, request.Token);
                if (request.IsCancellationRequested || coverLookup != request || song == null || song.Key != item.Key) return;
                if (bitmap != null)
                {
                    var brush = new ImageBrush(bitmap) { Stretch = Stretch.Uniform };
                    brush.Freeze();
                    coverBrush = brush;
                }
                else if (url != null) coverMessage = "Предпросмотр обложки недоступен";
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                if (coverLookup == request) coverMessage = "Не удалось загрузить обложку";
            }
            finally
            {
                if (coverLookup == request) coverLookup = null;
                request.Dispose();
            }
        }

        private async void LoadLyrics(Track item, CancellationToken cancel)
        {
            var request = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            lookup = request;
            Lyrics found;
            try { found = await library.Find(item, prefs.LocalOnly, request.Token,
                    item.FromAccount || prefs.LocalOnly ? prefs.LyricsFolder : null); }
            catch (UserNotice notice) { found = new Lyrics(notice.Message); }
            catch (Exception) { found = new Lyrics(item.FromAccount || prefs.LocalOnly ? "Ошибка чтения LRC" : "LRCLIB недоступен"); }
            if (!request.IsCancellationRequested && lookup == request) lyrics = found;
            if (lookup == request) lookup = null;
            request.Dispose();
        }

        private void ReadFile()
        {
            var track = song;
            if (track == null || demo) return;
            var dialog = new Microsoft.Win32.OpenFileDialog {
                Title = "Текст для «" + track.Title + "»", Filter = "Текст с таймкодами (*.lrc)|*.lrc"
            };
            if (dialog.ShowDialog(View) != true) return;
            try
            {
                if (song == null || track.Key != song.Key) { Info("Песня сменилась. Выберите текст для нового трека."); return; }
                var manual = LyricLibrary.ReadFile(dialog.FileName);
                if (lookup != null) lookup.Cancel();
                library.Add(track, manual);
                lyrics = manual;
                Render();
            }
            catch (UserNotice notice) { Info(notice.Message); }
            catch (Exception) { Info("Не удалось открыть файл. Сохраните LRC в кодировке UTF-8."); }
        }

        private async Task Stop()
        {
            timer.Stop();
            stopping = true;
            if (session != null) { session.Cancel(); session.Dispose(); session = null; }
            var client = discord;
            discord = null;
            var statusClient = personal;
            personal = null;
            song = null;
            lyrics = null;
            ClearCover();
            Controls();
            Render();
            if (client != null) await client.Stop();
            if (statusClient != null)
            {
                string problem = await statusClient.Stop();
                if (problem != null) Info(problem);
            }
            stopping = false;
            Controls();
            Render();
        }

        internal void ToggleDemo()
        {
            ClearCover();
            demo = !demo;
            if (demo)
            {
                demoStart = Clock.Ms;
                lyrics = new Lyrics("Демо без сети", "[00:00.00]Город зажигает фонари\n[00:04.50]На стекле рисует дождь\n" +
                    "[00:09.00]Я считаю окна до рассвета\n[00:13.50]А ты считаешь этажи\n[00:18.00]Слышишь, как по крышам ходит лето?\n");
                song = new Track { Title = "До рассвета", Artist = "Linecast", Duration = 22500, Playing = true, Sample = demoStart };
                timer.Start();
            }
            else { timer.Stop(); song = null; lyrics = null; }
            Controls();
            Render();
        }

        private bool offsetChanged;

        private void Shift(int amount)
        {
            if (amount != 0) offsetChanged = true;
            prefs.Offset = Math.Min(10000, Math.Max(-10000, prefs.Offset + amount));
            Btn("Offset").Content = (prefs.Offset / 1000d).ToString("+0.0;-0.0;0.0", CultureInfo.GetCultureInfo("ru-RU")) + " с";
        }

        private static string Time(int ms)
        {
            return (ms / 60000) + ":" + ((ms / 1000) % 60).ToString("00");
        }

        private void Render()
        {
            long now = Clock.Ms;
            if (demo) song.Sample = now - (now - demoStart) % song.Duration;
            int pos = song == null ? 0 : song.At(now);
            int total = song == null ? 0 : song.Duration;
            bool playing = song != null && song.Playing && pos < total;
            string line = song != null && lyrics != null ? lyrics.At(pos + prefs.Offset) : null;
            var current = Label("Current");
            current.Text = song == null ? (Running ? message : "Здесь появится текст") :
                !song.Playing ? "На паузе" : !playing ? "Смена трека…" :
                line ?? (lyrics != null && lyrics.Available ? "♪" : song.Title);
            current.FontSize = current.Text.Length > 100 ? 19 : current.Text.Length > 45 ? 23 : 30;
            current.MaxHeight = autoStatus.IsChecked == true && !Running ? 90 : 120;
            current.TextTrimming = TextTrimming.CharacterEllipsis;
            Label("TrackLabel").Text = song == null ?
                (Running ? "" : "Включите песню в Spotify и нажмите «Запустить»") :
                (playing && line == null && (lyrics == null || !lyrics.Available) ? song.Artist : song.Label);
            bool linked = song != null && song.Link != null;
            Label("TrackLabel").ToolTip = linked ? "Открыть трек в Spotify" : null;
            Label("TrackLabel").Cursor = linked ? System.Windows.Input.Cursors.Hand : null;
            Label("Origin").Text = lyrics == null ? "" : lyrics.Source;
            Label("PlayState").Text = demo ? "ДЕМО" : playing ? "СЕЙЧАС ИГРАЕТ" :
                song != null && !song.Playing ? "ПАУЗА" : "ОЖИДАНИЕ";
            Element<System.Windows.Shapes.Ellipse>("Dot").Fill = playing ? mint : muted;
            Label("Position").Text = Time(pos);
            Label("Duration").Text = Time(total);
            Element<Border>("Elapsed").Width = total > 0 ? Element<Grid>("Progress").ActualWidth * pos / total : 0;
            Btn("LrcFile").IsEnabled = Running && song != null;
            bool rpc = shareDiscord.IsChecked == true;
            Visible("CoverSettings", rpc);
            Label("CoverPrivacy").Text = Cloud ? "Картинка текущего альбома из Spotify." :
                "Для поиска в Deezer передаются название и исполнитель.";
            Label("SongTitle").Text = song == null ? "В ожидании трека" : song.Title;
            Label("SongArtist").Text = song == null ? "Открой Spotify и включи музыку" : song.Artist;
            Label("CoverHint").Text = showCover.IsChecked != true ? "Обложка отключена" :
                demo ? "Демонстрационная обложка" : coverMessage ?? "";
            Brush artwork = showCover.IsChecked == true ?
                (demo ? (Brush)View.Resources["DemoArtwork"] : coverBrush) : null;
            Element<Border>("MainArtwork").Background = artwork ?? new SolidColorBrush(Color.FromRgb(52,54,79));
            Visible("MainArtworkPlaceholder", artwork == null);
            Visible("DiscordSetup", rpc);
            Visible("DiscordPortal", rpc);
            Visible("PersonalPanel", !rpc);
            Visible("ActivityPanel", rpc);
            bool automatic = !rpc && !demo && autoStatus.IsChecked == true;
            Visible("AllLines", automatic);
            Visible("TokenArea", automatic && !Running && !stopping);
            currentLine = !rpc && song != null && pos < total ? line : null;
            if (rpc || song == null) copiedUntil = 0;
            if (!rpc)
            {
                Label("DiscordHint").ToolTip = null;
                bool available = !String.IsNullOrWhiteSpace(currentLine);
                Btn("CopyLine").IsEnabled = available;
                Btn("CopyLine").Content = now < copiedUntil ? "Скопировано" : "Копировать строку";
                if (automatic)
                {
                    bool ordered = allLines.IsChecked == true;
                    if (personal != null)
                    {
                        if (ordered) personal.UpdateAll(song == null ? null : song.Key, lyrics, pos + prefs.Offset, playing);
                        else personal.Update(playing ? currentLine : null);
                    }
                    Label("CopyHint").Text = stopping ? "Проверяю прежний статус…" :
                        personal == null ? "Будет изменён личный статус. Discord запрещает автоматизацию аккаунта и может его заблокировать." :
                        personal.Notice;
                    var hint = Label("DiscordHint");
                    hint.Text = personal != null && personal.Published != null ?
                        "В статусе: " + personal.Published : ordered ?
                        "Строки сменяются по таймкодам песни. Минимальный интервал — " +
                            (OrderedLyrics.MinUpdateMs / 1000) + " с." :
                        "Обновление личного статуса раз в 30 с. Короткие строки пропускаются.";
                    hint.ToolTip = hint.Text;
                    int waitSeconds = personal == null ? 0 : personal.WaitSeconds;
                    if (waitSeconds > 0)
                        Label("CopyHint").Text = "Следующая попытка обновить статус через " + waitSeconds + " с.";
                    if (ordered && personal != null && personal.BehindMs >= OrderedLyrics.MinUpdateMs)
                        Label("CopyHint").Text += " Задержка " + Time(personal.BehindMs) + ".";
                    return;
                }
                Label("CopyHint").Text = now < copiedUntil || available ?
                    "В Discord нажмите на облачко рядом с аватаром, вставьте строку (Ctrl+V) и нажмите «Сохранить»." :
                    song == null ? "Когда появится строка песни, её можно будет скопировать и вставить в статус рядом с аватаром." :
                    lyrics != null && lyrics.Available ? "Дождитесь следующей строки песни." :
                    "Для копирования нужен текст с таймкодами. Можно открыть свой файл LRC.";
                Label("DiscordHint").Text = demo ? "Демо ничего не отправляет в Discord." : "Без RPC. Строку можно скопировать вручную или включить автообновление.";
                return;
            }
            var preview = playing ? Activity.Create(song, line, pos, lyrics == null ? null : lyrics.Caption, showCover.IsChecked == true ? coverUrl : null) : null;
            if (discord != null) discord.Desired = preview;
            var ack = discord == null ? null : discord.Confirmed;
            var shown = discord == null ? preview : ack;
            bool showRpcArt = artwork != null && (discord == null || (ack != null && song != null && ack.Key == song.Key && ack.CoverUrl == coverUrl && ack.CoverUrl != null));
            Element<Border>("RpcArtwork").Background = showRpcArt ? artwork : new SolidColorBrush(Color.FromRgb(53,52,82));
            Visible("RpcArtworkPlaceholder", !showRpcArt);
            Label("Badge").Text = discord == null ? "Предпросмотр" : ack != null ? "Отправлено" : "Не отправлено";
            Label("Badge").Foreground = ack == null ? muted : mint;
            Label("Details").Text = shown != null ? shown.Details : !Running ? "Текущая строка песни" :
                preview == null ? "Нет активности" : "Ожидание Discord…";
            Label("State").Text = shown != null ? shown.State : !Running ? "Название трека и исполнитель" :
                preview == null ? "Текст не публикуется" : "Проверьте подключение к Discord";
            Label("Details").ToolTip = Label("Details").Text;
            Label("State").ToolTip = Label("State").Text;
            Label("DiscordHint").Text = discord != null ? discord.Status :
                demo ? "Демо ничего не отправляет в Discord." :
                String.IsNullOrWhiteSpace(discordInput.Text) ? "Введите свой Application ID. Без ID работает только предпросмотр." :
                "Автоматически обновляет активность «Слушает» в Discord для Windows.";
        }

        private void HideToTray()
        {
            if (tray == null)
            {
                tray = new Forms.NotifyIcon { Text = "Linecast", Icon = System.Drawing.Icon.ExtractAssociatedIcon(
                    Assembly.GetExecutingAssembly().Location) ?? System.Drawing.SystemIcons.Application };
                tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) Restore(); };
                var menu = new Forms.ContextMenuStrip();
                menu.Items.Add("Открыть Linecast", null, (s, e) => Restore());
                menu.Items.Add("Выйти", null, (s, e) => View.Close());
                tray.ContextMenuStrip = menu;
            }
            tray.Visible = true;
            View.Hide();
        }

        private void Restore()
        {
            View.Show();
            View.WindowState = WindowState.Normal;
            View.Activate();
            tray.Visible = false;
        }

        private async void OnClose(object sender, CancelEventArgs e)
        {
            if (canClose) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            View.IsEnabled = false;
            if (tray != null) tray.Dispose();
            if (login != null) login.Cancel();
            Save(false);
            timer.Stop();
            if (Running) await Stop();
            while (stopping) await Task.Delay(50);
            ClearCover();
            http.Dispose();
            canClose = true;
            await View.Dispatcher.InvokeAsync(new Action(View.Close));
        }
    }
}
