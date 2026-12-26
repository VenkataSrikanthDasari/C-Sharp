using System;
using System.Threading.Tasks;
using System.Windows.Input;

namespace GeoJsonExport
{
  /// <summary>
  /// A small ICommand for async work. It won't start a second run while one is going,
  /// and it re-checks CanExecute through WPF's CommandManager.
  /// </summary>
  internal sealed class AsyncCommand : ICommand
  {
    private readonly Func<object, Task> _execute;
    private readonly Func<object, bool> _canExecute;
    private bool _running;

    public AsyncCommand(Func<Task> execute, Func<bool> canExecute = null)
      : this(_ => execute(), canExecute == null ? null : _ => canExecute()) { }

    public AsyncCommand(Func<object, Task> execute, Func<object, bool> canExecute = null)
    {
      _execute = execute ?? throw new ArgumentNullException(nameof(execute));
      _canExecute = canExecute;
    }

    public event EventHandler CanExecuteChanged
    {
      add => CommandManager.RequerySuggested += value;
      remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object parameter) => !_running && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object parameter)
    {
      if (!CanExecute(parameter)) return;
      _running = true;
      CommandManager.InvalidateRequerySuggested();
      try
      {
        await _execute(parameter);
      }
      finally
      {
        _running = false;
        CommandManager.InvalidateRequerySuggested();
      }
    }
  }
}
