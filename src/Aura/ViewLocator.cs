using Aura.ViewModels;
using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace Aura;

/// <summary>
/// Resolves a view for a view model by naming convention:
/// <c>Aura.ViewModels.FooViewModel</c> → <c>Aura.Views.FooView</c>.
/// </summary>
public class ViewLocator : IDataTemplate
{
    public Control? Build(object? param)
    {
        if (param is null)
            return null;

        var name = param.GetType().FullName!
            .Replace("ViewModel", "View", StringComparison.Ordinal);
        var type = Type.GetType(name);

        if (type is not null)
            return (Control)Activator.CreateInstance(type)!;

        return new TextBlock { Text = "Not found: " + name };
    }

    public bool Match(object? data) => data is ViewModelBase;
}
