using System.Windows.Input;

namespace G6ControlCenter.Infrastructure;

public sealed class RelayCommand(Action<object?> execute, Predicate<object?> canExecute) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    public bool CanExecute(object? parameter) => canExecute(parameter);

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
            execute(parameter);
    }
}
