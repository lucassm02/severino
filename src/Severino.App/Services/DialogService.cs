using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Severino.App.Resources;
using Severino.App.ViewModels;
using Severino.App.Views;
using Severino.Core.Configuration;
using Severino.Contracts;
using Severino.Core.Discovery;
using Severino.Core.Dns;
using Severino.Core.Domains;
using Severino.Core.Routes;
using FluentMessageBox = Wpf.Ui.Controls.MessageBox;
using FluentResult = Wpf.Ui.Controls.MessageBoxResult;

namespace Severino.App.Services;

/// <param name="IngressRoutes">Web routes made from Ingress hosts.</param>
public sealed record ImportOutcome(IReadOnlyList<PlannedService> Services, IReadOnlyList<string> IngressRoutes);

public sealed class DialogService(RouteService routes, ServiceRouteService services, ServiceDiscovery discovery, ConfigService config, DomainInspector inspector, HttpsService https, Navigation navigation,
    DnsService? dns = null, DnsSync? dnsSync = null, AddressTests? tests = null)
{
    /// <summary>The "Testar endereço" window; with an address, the test starts by itself.</summary>
    public void TestAddress(string address = "")
    {
        if (tests is not null)
            new AddressTestWindow(new AddressTestViewModel(tests.Tester, tests.Facts, address)) { Owner = Application.Current.MainWindow }.ShowDialog();
    }

    /// <summary>The "Versões anteriores" window; returns the copy gone back to, or null when cancelled.</summary>
    public RestorePlan? Restore()
    {
        var viewModel = new RestoreViewModel(config);
        return new RestoreWindow(viewModel) { Owner = Application.Current.MainWindow }.ShowDialog() == true ? viewModel.Restored : null;
    }

    /// <summary>The DNS form for an entry of Severino's; returns it saved, or null when cancelled.</summary>
    public Task<DnsEntry?> EditDnsAsync(DnsEntry? existing, DnsEntry? draft = null)
    {
        var viewModel = new DnsEditorViewModel(dns!, dnsSync!, existing, draft: draft);
        var window = new DnsEditorWindow(viewModel) { Owner = Application.Current.MainWindow };
        return Task.FromResult(window.ShowDialog() == true ? viewModel.Saved : null);
    }

    /// <summary>The DNS form for a hosts line from outside Severino; true when the line was changed.</summary>
    public Task<bool> EditOutsideLineAsync(HostsLine line)
    {
        var viewModel = new DnsEditorViewModel(dns!, dnsSync!, null, line);
        var window = new DnsEditorWindow(viewModel) { Owner = Application.Current.MainWindow };
        return Task.FromResult(window.ShowDialog() == true);
    }

    /// <summary>
    /// Before Severino changes a hosts line that is not its own: says so, and shows the line as it
    /// is and as it will be, comment included.
    /// </summary>
    public static Task<bool> ConfirmOutsideChangeAsync(string title, string before, string after, string confirmText)
    {
        var content = new StackPanel { MaxWidth = 560 };
        content.Children.Add(Paragraph(
            Strings.Dialog_OutsideChange));
        content.Children.Add(new TextBlock { Text = Strings.Dialog_Before, FontWeight = FontWeights.SemiBold });
        content.Children.Add(Code(before.Trim()));
        content.Children.Add(new TextBlock { Text = Strings.Dialog_After, FontWeight = FontWeights.SemiBold });
        content.Children.Add(Code(after.Trim()));
        return ShowAsync(title, content, confirmText);
    }

    private static TextBlock Code(string text) => new()
    {
        Text = text,
        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 12),
    };

    /// <summary>The "Importar serviços" window; returns what was imported, or null when cancelled.</summary>
    /// <param name="start">The source to open on, with what is new there marked.</param>
    public ImportOutcome? ImportServices(ServiceOrigin? start = null)
    {
        var viewModel = new ImportServicesViewModel(discovery, services, config, dns?.Destinations(), routes, start);
        var window = new ImportServicesWindow(viewModel) { Owner = Application.Current.MainWindow };
        return window.ShowDialog() == true ? new ImportOutcome(viewModel.Result ?? [], viewModel.IngressRoutes) : null;
    }

    /// <summary>The service form; returns the saved route, or null when cancelled.</summary>
    public ServiceRoute? EditService(ServiceRoute? existing, ServiceRoute? draft = null)
    {
        var viewModel = new ServiceEditorViewModel(services, existing, dns?.Destinations(), draft, https);
        var window = new ServiceEditorWindow(viewModel) { Owner = Application.Current.MainWindow };
        return window.ShowDialog() == true ? viewModel.Saved : null;
    }

    /// <summary>Opens the route form; returns the saved route, or null when cancelled.</summary>
    /// <param name="group">For a new route, the group it starts in.</param>
    /// <param name="madeInstead">
    /// Called when the form turned into a service or a DNS entry, as it suggests for a database port
    /// or a network IP, and that was saved: the tab it lives in, and its name.
    /// </param>
    public RouteEntry? EditRoute(RouteEntry? existing, bool isCopy = false, string? group = null, Action<AppTab, string>? madeInstead = null)
    {
        var viewModel = new RouteEditorViewModel(routes, inspector, https, navigation, existing, isCopy, dns?.Destinations());
        if (group is not null)
            viewModel.Group = group;
        var window = new RouteEditorWindow(viewModel) { Owner = Application.Current.MainWindow };
        if (window.ShowDialog() == true)
            return viewModel.Saved;
        if (viewModel.SwitchRequested is { } other)
            MakeInstead(other, madeInstead);
        return null;
    }

    private async void MakeInstead(NameKindSwitch other, Action<AppTab, string>? made)
    {
        List<string> names = other.Name.Length > 0 ? [other.Name] : [];
        if (other.Kind == NameKind.Service)
        {
            var draft = new ServiceRoute { Names = names, Ports = [new ServicePort { Port = other.Port, TargetHost = other.Host, TargetPort = other.Port }] };
            if (EditService(null, draft) is { } service)
                made?.Invoke(AppTab.Services, service.Names[0]);
        }
        else if (await EditDnsAsync(null, new DnsEntry { Names = names, Address = other.Host }) is { } entry)
        {
            made?.Invoke(AppTab.Dns, entry.Names[0]);
        }
    }

    /// <summary>Asks for one line of text; null when cancelled.</summary>
    public static async Task<string?> PromptAsync(string title, string message, string initial, string confirmText)
    {
        var box = new Wpf.Ui.Controls.TextBox { Text = initial, Margin = new Thickness(0, 0, 0, 4) };
        var content = new StackPanel { MaxWidth = 460 };
        content.Children.Add(Paragraph(message));
        content.Children.Add(box);
        box.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        return await ShowAsync(title, content, confirmText) ? box.Text : null;
    }

    /// <summary>The first-run wizard, over the main window.</summary>
    public static void ShowFirstRun(FirstRunViewModel viewModel) =>
        new FirstRunWindow(viewModel) { Owner = Application.Current.MainWindow }.ShowDialog();

    public static void ShowMessage(string title, string message) =>
        MessageBox.Show(Application.Current.MainWindow, message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    /// <summary>A yes/no question in the app's own style.</summary>
    public static Task<bool> ConfirmAsync(string title, string message, string confirmText) =>
        ShowAsync(title, Paragraph(message), confirmText);

    /// <summary>
    /// Explains Windows' security warning before it shows, with the name and thumbprint to check
    /// in it. <paramref name="lead"/> says why, when the user did not ask for it directly.
    /// </summary>
    public static Task<bool> ConfirmTrustAsync(string title, TrustPrompt prompt, string? lead = null)
    {
        var content = new StackPanel { MaxWidth = 460 };
        if (lead is not null)
            content.Children.Add(Paragraph(lead));
        content.Children.Add(Paragraph(
            Strings.Dialog_TrustIntro));
        content.Children.Add(new TextBlock { Text = prompt.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock
        {
            Text = string.Format(Strings.Dialog_Thumbprint, prompt.Thumbprint),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Margin = new Thickness(0, 2, 0, 12),
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(Paragraph(string.Format(Strings.Dialog_CaSignsOnly, HttpsService.DescribeNames(prompt.Names))));
        if (prompt.ReplacesCurrent)
            content.Children.Add(Paragraph(Strings.Dialog_RemoveOldCa));
        return ShowAsync(title, content, Strings.FirstRun_Continue);
    }

    /// <summary>An information box in the app's own style.</summary>
    public static async Task ShowInfoAsync(string title, string message)
    {
        var box = new FluentMessageBox
        {
            Title = title,
            Content = Paragraph(message),
            CloseButtonText = "OK",
            Owner = Application.Current.MainWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        await box.ShowDialogAsync();
    }

    /// <summary>Strings.Settings_CleanUp: confirmed, and whether to delete the routes and settings too.</summary>
    public static async Task<(bool Confirmed, bool DeleteData)> ConfirmCleanupAsync()
    {
        var deleteData = new CheckBox { Content = Strings.Dialog_CleanUpDeleteData, Margin = new Thickness(0, 0, 0, 4) };
        var content = new StackPanel { MaxWidth = 460 };
        content.Children.Add(Paragraph(
            Strings.Dialog_CleanUpText));
        content.Children.Add(Paragraph(Strings.Dialog_CleanUpKeep));
        content.Children.Add(deleteData);
        var confirmed = await ShowAsync(Strings.Settings_CleanUp, content, Strings.Dialog_CleanUpButton);
        return (confirmed, deleteData.IsChecked == true);
    }

    /// <summary>Asks for a file to open; null when cancelled.</summary>
    public static string? PickOpenPath(string filter)
    {
        var dialog = new OpenFileDialog
        {
            Filter = filter,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
    }

    /// <summary>Asks where to save a file; null when cancelled.</summary>
    public static string? PickSavePath(string fileName, string filter)
    {
        var dialog = new SaveFileDialog
        {
            FileName = fileName,
            Filter = filter,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null;
    }

    private static async Task<bool> ShowAsync(string title, object content, string confirmText)
    {
        var box = new FluentMessageBox
        {
            Title = title,
            Content = content,
            PrimaryButtonText = confirmText,
            CloseButtonText = Strings.Common_Cancel,
            Owner = Application.Current.MainWindow,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        return await box.ShowDialogAsync() == FluentResult.Primary;
    }

    /// <summary>
    /// The preview of a project file before applying it: what comes in, what changes, what
    /// leaves and what cannot come in, item by item, with where each one points.
    /// </summary>
    public static Task<bool> ConfirmProjectAsync(ProjectPlan plan, string path)
    {
        var panel = new StackPanel { MaxWidth = 460 };
        panel.Children.Add(Paragraph(string.Format(Strings.Project_PreviewLead, plan.Name, path)));
        void Section(string heading, IEnumerable<string> lines)
        {
            var list = lines.ToList();
            if (list.Count == 0)
                return;
            panel.Children.Add(new TextBlock { Text = heading, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 4) });
            foreach (var line in list)
                panel.Children.Add(new TextBlock { Text = "• " + line, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 0, 0, 2) });
            panel.Children.Add(new Border { Height = 8 });
        }
        string Line(ProjectItem item) => string.Format(Strings.Project_ItemLine, item.Kind switch
        {
            ProjectItemKind.Route => Strings.Project_KindRoute,
            ProjectItemKind.Service => Strings.Project_KindService,
            _ => Strings.Project_KindDns,
        }, item.Name, item.Detail);
        Section(Strings.Project_Added, plan.Items.Where(i => i.Change == ProjectChange.Added).Select(Line));
        Section(Strings.Project_Changed, plan.Items.Where(i => i.Change == ProjectChange.Changed).Select(Line));
        Section(Strings.Project_Removed, plan.Items.Where(i => i.Change == ProjectChange.Removed).Select(Line));
        Section(Strings.Project_Refused, plan.Refused.Select(r => $"{r.Domain}: {r.Reason}"));
        var unchanged = plan.Items.Count(i => i.Change == ProjectChange.Unchanged);
        if (unchanged > 0)
            panel.Children.Add(Paragraph(string.Format(Strings.Project_Unchanged, unchanged)));
        if (!plan.HasChanges)
            panel.Children.Add(Paragraph(Strings.Project_NothingToDo));
        var content = new ScrollViewer { Content = panel, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return ShowAsync(string.Format(Strings.Project_PreviewTitle, plan.Name), content, Strings.Project_Apply);
    }

    private static TextBlock Paragraph(string text) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12), MaxWidth = 460 };
}
