using Severino.App.ViewModels;
using Wpf.Ui.Controls;

namespace Severino.App.Views;

public partial class AddressTestWindow : FluentWindow
{
    public AddressTestWindow(AddressTestViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        Closed += (_, _) => viewModel.Stop();
        Loaded += (_, _) =>
        {
            AddressBox.Focus();
            AddressBox.SelectAll();
            // Opened from a row: the address is known, so the test starts by itself.
            if (viewModel.Address.Length > 0)
                viewModel.RunCommand.Execute(null);
        };
    }
}
