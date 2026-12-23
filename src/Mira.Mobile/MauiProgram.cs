using Mira.Mobile.Core;
using Mira.Mobile.Pages;
#if ANDROID
using Mira.Mobile.Platforms.Android;
#endif

namespace Mira.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("Orbitron-Bold.ttf", "Orbitron");
                fonts.AddFont("Rajdhani-Medium.ttf", "Rajdhani");
                fonts.AddFont("Rajdhani-Bold.ttf", "RajdhaniBold");
                fonts.AddFont("ShareTechMono-Regular.ttf", "ShareTechMono");
            });

#if ANDROID
        builder.ConfigureMauiHandlers(handlers => handlers.AddHandler<Hud.ZoomImage, ZoomImageHandler>());
#endif

        builder.Services.AddSingleton<AppSettings>();
        builder.Services.AddSingleton(_ => new UploadQueue(Path.Combine(FileSystem.AppDataDirectory, "queue.db")));
        builder.Services.AddSingleton<BackupEngine>();
        builder.Services.AddSingleton<FileImporter>();
        builder.Services.AddSingleton<RemoteLibrary>();
        builder.Services.AddSingleton<FileActions>();
        builder.Services.AddSingleton<AppUpdater>();
        builder.Services.AddSingleton<UpdateActions>();
#if ANDROID
        builder.Services.AddSingleton<AndroidBackupNotifications>();
        builder.Services.AddSingleton<IBackupNotifications>(sp => sp.GetRequiredService<AndroidBackupNotifications>());
        builder.Services.AddSingleton<IMediaSource, AndroidMediaSource>();
        builder.Services.AddSingleton<IDeviceConditions, AndroidDeviceConditions>();
        builder.Services.AddSingleton<IBackupScheduler, WorkManagerScheduler>();
        builder.Services.AddSingleton<IFileSaver, AndroidFileSaver>();
        builder.Services.AddSingleton<IPackageInstaller, AndroidPackageInstaller>();
        builder.Services.AddSingleton<IVideoPlayer, AndroidVideoPlayer>();
        builder.Services.AddSingleton<IDocumentPicker, AndroidDocumentPicker>();
        builder.Services.AddSingleton<IQrScanner, GoogleCodeScanner>();
#endif

        builder.Services.AddSingleton<AppShell>();
        builder.Services.AddSingleton<HomePage>();
        builder.Services.AddSingleton<QueuePage>();
        builder.Services.AddSingleton<LibraryPage>();
        builder.Services.AddSingleton<SettingsPage>();
        builder.Services.AddTransient<PairPage>();

        return builder.Build();
    }
}
