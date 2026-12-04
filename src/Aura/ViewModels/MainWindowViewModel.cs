using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Aura.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    [ObservableProperty]
    private string _greeting = "Welcome to Aura";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClickSummary))]
    private int _clickCount;

    public string ClickSummary => ClickCount == 0
        ? "Nothing yet. Press the button to get started."
        : $"You pressed the button {ClickCount} time{(ClickCount == 1 ? "" : "s")}.";

    [RelayCommand]
    private void Increment() => ClickCount++;

    [RelayCommand(CanExecute = nameof(CanReset))]
    private void Reset() => ClickCount = 0;

    private bool CanReset() => ClickCount > 0;

    partial void OnClickCountChanged(int value) => ResetCommand.NotifyCanExecuteChanged();
}
