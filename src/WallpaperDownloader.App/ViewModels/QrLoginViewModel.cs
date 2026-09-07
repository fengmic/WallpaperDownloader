using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QRCoder;
using WallpaperDownloader.Core.Models;
using WallpaperDownloader.Core.Services;

namespace WallpaperDownloader.App.ViewModels;

public partial class QrLoginViewModel : ObservableObject, IDisposable
{
    private readonly ISteamSessionService _sessionService;
    private readonly CancellationTokenSource _cancellation = new();
    private bool _started;

    public QrLoginViewModel(ISteamSessionService sessionService)
    {
        _sessionService = sessionService;
        _sessionService.QrChallengeChanged += OnQrChallengeChanged;
        _sessionService.SessionChanged += OnSessionChanged;
    }

    [ObservableProperty]
    private ImageSource? _qrImage;

    [ObservableProperty]
    private string _status = "正在连接 Steam...";

    public event EventHandler? CloseRequested;

    public async Task StartAsync()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        try
        {
            await _sessionService.SignInWithQrAsync(_cancellation.Token);
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Status = exception.Message;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        _cancellation.Cancel();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _sessionService.QrChallengeChanged -= OnQrChallengeChanged;
        _sessionService.SessionChanged -= OnSessionChanged;
        _cancellation.Cancel();
        _cancellation.Dispose();
    }

    private void OnQrChallengeChanged(object? sender, QrLoginChallenge challenge) =>
        OnUi(() =>
        {
            QrImage = CreateQrImage(challenge.ChallengeUri.AbsoluteUri);
            Status = "请在 Steam 手机应用中确认登录";
        });

    private void OnSessionChanged(object? sender, SteamSessionSnapshot snapshot) =>
        OnUi(() => Status = snapshot.Message);

    private static ImageSource CreateQrImage(string payload)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        using var code = new PngByteQRCode(data);
        var bytes = code.GetGraphic(10);
        using var stream = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current.Dispatcher;
        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _ = dispatcher.InvokeAsync(action);
        }
    }
}
