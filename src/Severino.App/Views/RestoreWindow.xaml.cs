using Severino.App.ViewModels;
using Wpf.Ui.Controls;

namespace Severino.App.Views;

public partial class RestoreWindow : FluentWindow
{
    public RestoreWindow(RestoreViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        viewModel.CloseRequested += (_, restored) => DialogResult = restored;
    }
}
