using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using TokenSnip.App.ViewModels;

namespace TokenSnip.App.Views;

public sealed partial class MainWindow : Window, IMainWindowHost
{
    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff"
    };

    private WindowState _stateBeforeHide = WindowState.Normal;

    public MainWindow()
    {
        InitializeComponent();

        CutMapOverlay.RegionClicked += OnCutMapRegionClicked;

        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);
        AddHandler(KeyDownEvent, OnWindowKeyDown);
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    public Task HideForCaptureAsync()
    {
        _stateBeforeHide = WindowState;
        Hide();
        return Task.CompletedTask;
    }

    public Task RestoreAfterCaptureAsync()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = _stateBeforeHide == WindowState.Minimized
                ? WindowState.Normal
                : _stateBeforeHide;
        }

        Activate();
        return Task.CompletedTask;
    }

    public async Task<byte[]?> ShowRegionOverlayAsync(byte[] fullScreenPngBytes)
    {
        return await SnipOverlayWindow.ShowAndCropAsync(null, fullScreenPngBytes);
    }

    public async Task<string?> PickOpenImageFileAsync()
    {
        if (!StorageProvider.CanOpen)
        {
            return null;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Screenshot",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Images")
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.tif", "*.tiff"]
                }
            ]
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickSaveOutputFileAsync(string suggestedFileName, string extension, string fileTypeName)
    {
        if (!StorageProvider.CanSave)
        {
            return null;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save TokenSnip Output",
            SuggestedFileName = suggestedFileName,
            DefaultExtension = extension,
            FileTypeChoices =
            [
                new FilePickerFileType(fileTypeName)
                {
                    Patterns = [$"*.{extension}"]
                }
            ]
        });

        return file?.TryGetLocalPath();
    }

    private void OnCutMapRegionClicked(object? sender, string regionId)
    {
        ViewModel?.CycleRegionOverride(regionId);
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        var hasImage = TryGetDroppedImagePath(e) is not null;
        e.DragEffects = hasImage ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnWindowDrop(object? sender, DragEventArgs e)
    {
        var path = TryGetDroppedImagePath(e);
        if (path is null || ViewModel is null)
        {
            return;
        }

        e.Handled = true;
        await ViewModel.LoadImageFromPathAsync(path);
    }

    private static string? TryGetDroppedImagePath(DragEventArgs e)
    {
        var files = e.Data.GetFiles();
        if (files is null)
        {
            return null;
        }

        foreach (var item in files)
        {
            var localPath = item.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(localPath))
            {
                continue;
            }

            var ext = Path.GetExtension(localPath);
            if (SupportedImageExtensions.Contains(ext))
            {
                return localPath;
            }
        }

        return null;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var vm = ViewModel;
        if (vm is null)
        {
            return;
        }

        var primaryModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if ((e.KeyModifiers & primaryModifier) == 0)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.V:
                e.Handled = true;
                vm.PasteFromClipboardCommand.Execute(null);
                break;

            case Key.C:
                // Allow normal text copy when the user has highlighted text inside the Markdown TextBox.
                if (FocusManager?.GetFocusedElement() is TextBox textBox
                    && !string.IsNullOrEmpty(textBox.SelectedText))
                {
                    return;
                }

                if (vm.CopyPrimaryOutputCommand.CanExecute(null))
                {
                    e.Handled = true;
                    vm.CopyPrimaryOutputCommand.Execute(null);
                }
                break;

            case Key.K:
                if (vm.ClearCaptureCommand.CanExecute(null))
                {
                    e.Handled = true;
                    vm.ClearCaptureCommand.Execute(null);
                }
                break;

            case Key.O:
                e.Handled = true;
                vm.OpenImageFileCommand.Execute(null);
                break;

            case Key.S:
                if (vm.SaveOutputCommand.CanExecute(null))
                {
                    e.Handled = true;
                    vm.SaveOutputCommand.Execute(null);
                }
                break;

            case Key.N:
                e.Handled = true;
                vm.SnipRegionCommand.Execute(null);
                break;
        }
    }
}
