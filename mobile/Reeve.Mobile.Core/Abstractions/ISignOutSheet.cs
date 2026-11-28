using System.Windows.Input;

namespace Reeve.Mobile.Core.Abstractions;

public interface ISignOutSheet
{
    void Show(ICommand confirmCommand, ICommand cancelCommand);

    void Close();
}
