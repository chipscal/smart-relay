using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace Clab.Smart.Relay.App
{
    public sealed class AdminPage : ContentPage
    {
        private readonly Button _createCa      = new() { Text = "Create private CA" };
        private readonly Button _replaceCa     = new() { Text = "Replace private CA" };
        private readonly Button _importCa      = new() { Text = "Import public CA certificate" };
        private readonly Entry  _caYears       = CreateYearsEntry("5", "Private CA validity in years");
        private readonly Label  _caStatus      = new() { LineBreakMode = LineBreakMode.WordWrap };
        private readonly Label  _caMessage     = new() { LineBreakMode = LineBreakMode.WordWrap, IsVisible = false };
        private readonly Entry  _host          = new() { Placeholder = "Broker hostname or IP address", Keyboard = Keyboard.Url,
                IsTextPredictionEnabled = false };
        private readonly Entry  _brokerYears   = CreateYearsEntry("1", "Broker certificate validity in years");
        private readonly Button _broker        = new() { Text = "Export broker certificate and key" };
        private readonly Entry  _device        = new() { Placeholder = "Device UID", IsTextPredictionEnabled = false };
        private readonly Entry  _deviceYears   = CreateYearsEntry("1", "Device certificate validity in years");
        private readonly Button _relay         = new() { Text = "Export device certificate and key" };
        private readonly Label  _status        = new() { LineBreakMode = LineBreakMode.WordWrap };
        private bool _hasCa;
        private bool _busy;

        public AdminPage()
        {
            Title = "Broker certificates";
            _createCa.Clicked += async (_, _) => await RunAsync(async () =>
            {
                await BrokerCertificateAuthority.CreateAsync(ReadYears(_caYears));
                await RefreshCaAsync();
                SetMessage(_caMessage, "Private CA created.");
            }, _caMessage);
            _replaceCa.Clicked += async (_, _) => await RunAsync(ReplaceCaAsync, _caMessage);
            _importCa.Clicked += async (_, _) => await RunAsync(ImportCaAsync, _caMessage);
            _broker.Clicked += async (_, _) => await RunAsync(async () =>
                    await ExportAsync(await BrokerCertificateAuthority.IssueBrokerAsync(_host.Text, ReadYears(_brokerYears))));
            _relay.Clicked += async (_, _) => await RunAsync(async () =>
                    await ExportAsync(await BrokerCertificateAuthority.IssueDeviceAsync(_device.Text, ReadYears(_deviceYears))));

            Content = new ScrollView
            {
                Content = new VerticalStackLayout
                {
                    Padding = 24,
                    Spacing = 16,
                    MaximumWidthRequest = 520,
                    HorizontalOptions = LayoutOptions.Fill,
                    Children =
                    {
                        new Label { Text = "Certificate authority", FontAttributes = FontAttributes.Bold },
                        _caStatus,
                        CreateValidityRow(_caYears),
                        _createCa,
                        _replaceCa,
                        _importCa,
                        _caMessage,
                        new Label { Text = "Remote broker", FontAttributes = FontAttributes.Bold },
                        _host,
                        CreateValidityRow(_brokerYears),
                        _broker,
                        new Label { Text = "Relay device", FontAttributes = FontAttributes.Bold },
                        _device,
                        CreateValidityRow(_deviceYears),
                        _relay,
                        _status
                    }
                }
            };
            UpdateControls();
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            _ = RunAsync(RefreshCaAsync, _caMessage);
        }

        private async Task RefreshCaAsync()
        {
            try
            {
                var authority = await BrokerCertificateAuthority.GetAuthorityInfoAsync();
                _hasCa = authority != null;
                _caStatus.Text = authority == null
                        ? "Create a private CA to issue certificates, or import its public certificate to connect."
                        : $"Private CA expires {authority.ExpiresUtc:yyyy-MM-dd HH:mm:ss} UTC.\nSHA-256 fingerprint: {authority.Fingerprint}";
            }
            catch (CryptographicException)
            {
                _hasCa = true;
                _caStatus.Text = "Could not read the stored CA. Replace it to create a new signing key.";
            }
        }

        private async Task ReplaceCaAsync()
        {
            var years = ReadYears(_caYears);
            _caMessage.IsVisible = false;
            var replace = await DisplayAlertAsync("Replace private CA?",
                    $"This creates a new private CA and signing key, valid for {years} year(s). Reissue and install the broker and device certificates to use the new CA.",
                    "Replace CA", "Cancel");
            if (!replace)
                return;

            SetMessage(_caMessage, "Replacing the private CA…");
            await BrokerCertificateAuthority.ResetAsync(years);
            await RefreshCaAsync();
            SetMessage(_caMessage, "Private CA replaced.");
        }

        private async Task ImportCaAsync()
        {
            var selection = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Select the public CA certificate" });
            if (selection == null)
                return;

            await using var file = await selection.OpenReadAsync();
            var fingerprint = await BrokerCertificateAuthority.ImportPublicCertificateAsync(file);
            SetMessage(_caMessage, $"Public CA imported for manual TLS connections. SHA-256 fingerprint: {fingerprint}");
        }

        private async Task RunAsync(Func<Task> action, Label status = null)
        {
            if (_busy)
                return;

            _busy = true;
            UpdateControls();
            try
            {
                await action();
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"Certificate administration failed with {exception.GetType().Name}.");
                SetMessage(status ?? _status, exception is ArgumentException or InvalidOperationException
                        ? exception.Message : "Could not complete the certificate operation.");
            }
            finally
            {
                _busy = false;
                UpdateControls();
            }
        }

        private static void SetMessage(Label label, string message)
        {
            label.Text = message;
            label.IsVisible = true;
        }

        private async Task ExportAsync(CertificateBundle bundle)
        {
            var expiration = $"Certificate expires {bundle.ExpiresUtc:yyyy-MM-dd HH:mm} UTC.";
            _status.Text = bundle.LimitedByCa ? $"Validity limited by the CA. {expiration}" : expiration;
            try
            {
#if WINDOWS
                var picker = new Windows.Storage.Pickers.FileSavePicker
                {
                    SuggestedFileName = Path.GetFileNameWithoutExtension(bundle.FileName)
                };
                picker.FileTypeChoices.Add("ZIP archive", [".zip"]);
                var window = (Microsoft.UI.Xaml.Window)Window.Handler.PlatformView;
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
                var file = await picker.PickSaveFileAsync();
                if (file != null)
                {
                    await Windows.Storage.FileIO.WriteBytesAsync(file, bundle.Content);
                    _status.Text = $"Certificate bundle saved. {_status.Text}";
                }
#else
                var directory = Path.Combine(FileSystem.CacheDirectory, "sharing-root");
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, bundle.FileName);
                await File.WriteAllBytesAsync(path, bundle.Content);
                await Share.Default.RequestAsync(new ShareFileRequest("Export certificate bundle", new ShareFile(path)));
#endif
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bundle.Content);
            }
        }

        private void UpdateControls()
        {
            _caYears.IsEnabled = !_busy;
            _createCa.IsEnabled = !_busy && !_hasCa;
            _createCa.IsVisible = !_hasCa;
            _replaceCa.IsEnabled = !_busy && _hasCa;
            _replaceCa.IsVisible = _hasCa;
            _importCa.IsEnabled = !_busy;
            _host.IsEnabled = _broker.IsEnabled = _device.IsEnabled = _relay.IsEnabled = !_busy && _hasCa;
            _brokerYears.IsEnabled = _deviceYears.IsEnabled = !_busy && _hasCa;
        }

        private static Entry CreateYearsEntry(string value, string description)
        {
            var entry = new Entry { Text = value, Keyboard = Keyboard.Numeric, MinimumWidthRequest = 76 };
            SemanticProperties.SetDescription(entry, description);
            return entry;
        }

        private static View CreateValidityRow(Entry entry)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitionCollection
                    { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 12 };
            row.Add(new Label { Text = "Validity in years", VerticalOptions = LayoutOptions.Center }, column: 0);
            row.Add(entry, column: 1);
            return row;
        }

        private static int ReadYears(Entry entry)
        {
            if (int.TryParse(entry.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var years) && years > 0)
                return years;

            throw new ArgumentException("Enter a positive whole number of years.");
        }
    }
}
