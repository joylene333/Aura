using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FlowDesk.ViewModels;

namespace FlowDesk.Views;

public partial class ConnectView : UserControl
{
    public ConnectView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => FocusKey();
    }

    /// <summary>A narrow window has room for the form only.</summary>
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Side.IsVisible = e.NewSize.Width >= 640;
    }

    private void FocusKey() => Dispatcher.UIThread.Post(() => KeyBox.Focus(), DispatcherPriority.Loaded);

    /// <summary>The key can be pasted at once, whenever the screen opens.</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible) FocusKey();
    }

    private async void PasteKey(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && DataContext is MainWindowViewModel model
                && await clipboard.TryGetTextAsync() is { Length: > 0 } text)
                model.PairingKeyInput = text.Trim();
        }
        catch (Exception)
        {
            // Another program holds the clipboard: the box still takes Ctrl+V.
        }
        KeyBox.Focus();
    }
}
