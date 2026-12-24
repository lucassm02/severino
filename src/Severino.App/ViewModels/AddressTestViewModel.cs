using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Severino.App.Resources;
using Severino.Proxy;

namespace Severino.App.ViewModels;

/// <summary>One step of the test, as the window shows it.</summary>
public sealed record AddressStepRow(AddressStep Step)
{
    public AddressStepResult Result => Step.Result;
    public string Text => Step.Text;
    public string? Advice => Step.Advice;

    public string Title => Step.Kind switch
    {
        AddressStepKind.Name => Strings.AddressTest_Name,
        AddressStepKind.Resolution => Strings.AddressTest_Resolution,
        AddressStepKind.Port => Strings.AddressTest_Port,
        AddressStepKind.Certificate => Strings.AddressTest_Certificate,
        AddressStepKind.Target => Strings.AddressTest_Target,
        _ => Strings.AddressTest_Answer,
    };

    /// <summary>The icon in words, for screen readers and the copied text.</summary>
    public string ResultText => Result switch
    {
        AddressStepResult.Ok => Strings.AddressTest_Ok,
        AddressStepResult.Warning => Strings.AddressTest_Warning,
        AddressStepResult.Failed => Strings.AddressTest_Failed,
        _ => Strings.AddressTest_Skipped,
    };

    // Screen readers read the item's ToString.
    public override string ToString() => $"{Title}, {ResultText}: {Text}{(Advice is null ? "" : " " + Advice)}";
}

/// <summary>"Testar endereço": follows a name step by step and says where it stops.</summary>
public sealed partial class AddressTestViewModel(AddressTester tester, Func<AddressFacts> facts, string address = "") : ObservableObject
{
    private CancellationTokenSource? _running;

    [ObservableProperty]
    public partial string Address { get; set; } = address;

    [ObservableProperty]
    public partial string? Error { get; set; }

    partial void OnAddressChanged(string value) => Error = null;

    public ObservableCollection<AddressStepRow> Steps { get; } = [];

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    /// <summary>"Parou em: Destino", "Tudo certo"; null until a test ends.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDone))]
    public partial string? Conclusion { get; set; }

    public bool IsDone => Conclusion is not null;

    /// <summary>Starts over when one is running: the address may have changed.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task RunAsync()
    {
        if (AddressTester.Parse(Address) is not { } parsed)
        {
            Error = Strings.AddressTest_Invalid;
            return;
        }
        Stop();
        var running = _running = new CancellationTokenSource();
        Steps.Clear();
        Conclusion = null;
        IsRunning = true;
        try
        {
            var steps = new Progress<AddressStep>(step =>
            {
                if (running == _running)
                    Steps.Add(new(step));
            });
            // Off the UI thread: name lookups can block it for seconds.
            var result = await Task.Run(() => tester.RunAsync(parsed, facts(), ((IProgress<AddressStep>)steps).Report, running.Token), running.Token);
            if (running != _running)
                return;
            // The reports come through the dispatcher and may still be on their way.
            Steps.Clear();
            _running = null;
            foreach (var step in result)
                Steps.Add(new(step));
            Conclusion = Conclude([.. Steps]);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_running is null || _running == running)
                IsRunning = false;
        }
    }

    /// <summary>Closing the window, or another test: nobody waits for this one.</summary>
    public void Stop()
    {
        _running?.Cancel();
        _running = null;
    }

    public static string Conclude(IReadOnlyList<AddressStepRow> steps) =>
        steps.FirstOrDefault(s => s.Result == AddressStepResult.Failed) is { } failed ? string.Format(Strings.AddressTest_StoppedAt, failed.Title)
        : steps.Any(s => s.Result == AddressStepResult.Warning) ? Strings.AddressTest_WithWarnings
        : steps.Any(s => s is { Result: AddressStepResult.Skipped, Step.Kind: AddressStepKind.Port }) ? Strings.AddressTest_NameOnly
        : Strings.AddressTest_AllGood;

    [RelayCommand]
    private void Copy() => Clipboard.SetText($"{Address.Trim()}: {Conclusion}{Environment.NewLine}{string.Join(Environment.NewLine, Steps)}");
}
