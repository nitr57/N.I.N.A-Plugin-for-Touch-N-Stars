using System.Text.Json;
using TouchNStars.Server.Services;
using Xunit;

namespace TouchNStars.Tests;

public sealed class StarDetectionOptimizerSessionTests : IDisposable
{
    private enum Mode { Replay, Live }

    private sealed class Command(Func<Task> run)
    {
        public bool CanExecute(object _) => true;

        public Task ExecuteAsync(object _) => run();
    }

    private sealed class Wizard
    {
        public string CurrentStep { get; set; } = "SelectSource";

        public Mode SourceMode { get; set; }

        public bool IsLive => SourceMode == Mode.Live;

        public bool IsReplay => !IsLive;

        public List<string> SourcePaths { get; } = ["a", "b"];

        public int RunCount
        {
            get => SourcePaths.Count;
            set => SourcePaths.RemoveRange(value, SourcePaths.Count - value);
        }

        public int SelectedRunIndex { get; set; }

        public string[] ResultSourcePaths => ["first", "second"];

        public object[] RunComparisons => [new { CurrentStars = 0, ResultSigma = double.NaN }];

        public object SelectedCurve => new { Label = ResultSourcePaths[SelectedRunIndex] };

        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<string, string, bool>? Confirm { get; set; }

        public Command StartCommand => new(() => Finished.Task);

        public Command AcceptCommand => new(() =>
        {
            if (Confirm!("Accept", "Apply settings?"))
            {
                Finished.TrySetResult();
            }

            return Task.CompletedTask;
        });

        public Command CancelCommand => new(() =>
        {
            Finished.TrySetResult();
            return Task.CompletedTask;
        });
    }

    private readonly Wizard wizard = new();
    private readonly StarDetectionOptimizerSession session;

    public StarDetectionOptimizerSessionTests()
    {
        session = new StarDetectionOptimizerSession(typeof(Wizard), confirm =>
        {
            wizard.Confirm = confirm;
            return wizard;
        });
    }

    [Fact]
    public void LiveSwitchResetsCountAndRejectsStaleReplayWrites()
    {
        var before = (string)session.GetState()["Revision"];
        session.SetProperty("SourceMode", JsonSerializer.SerializeToElement("Live"), before);
        Assert.True(wizard.IsLive);
        Assert.Equal(1, wizard.RunCount);
        Assert.Throws<InvalidOperationException>(() => session.SetProperty("RunCount", JsonSerializer.SerializeToElement(2)));
        Assert.Throws<InvalidOperationException>(() => session.SetSourcePath(0, null));
        Assert.Throws<InvalidOperationException>(() => session.Execute("StartCommand", before));
    }

    [Fact]
    public void ResumedLiveSessionCannotCaptureSeveralSweeps()
    {
        wizard.SourceMode = Mode.Live;
        Assert.NotNull(session.Execute("StartCommand"));
        Assert.False((bool)session.GetState()["CommandPending"]);
    }

    [Fact]
    public async Task StartImmediatelyLocksInputsButAllowsCancel()
    {
        Assert.Null(session.Execute("StartCommand"));
        Assert.True((bool)session.GetState()["CommandPending"]);
        Assert.NotNull(session.Execute("StartCommand"));
        Assert.Throws<InvalidOperationException>(() => session.SetProperty("SourceMode", JsonSerializer.SerializeToElement("Live")));
        Assert.Throws<InvalidOperationException>(() => session.SetProperty("RunCount", JsonSerializer.SerializeToElement(1)));
        Assert.Throws<InvalidOperationException>(() => session.SetSourcePath(1, null));
        Assert.Equal("b", wizard.SourcePaths[1]);
        Assert.Null(session.Execute("CancelCommand"));
        await wizard.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ConfirmationCanBePolledAndAnsweredWhileEditsAreLocked()
    {
        wizard.CurrentStep = "Summary";
        Assert.Null(session.Execute("AcceptCommand"));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (session.GetState()["PendingConfirmation"] == null)
        {
            await Task.Delay(10, limit.Token);
        }

        var state = session.GetState();
        var confirmation = (Dictionary<string, object>)state["PendingConfirmation"];
        Assert.Throws<InvalidOperationException>(() => session.SetProperty("SelectedRunIndex", JsonSerializer.SerializeToElement(1)));
        Assert.True(session.Answer((int)confirmation["Id"], true, (string)state["Revision"]));
        await wizard.Finished.Task.WaitAsync(limit.Token);
    }

    [Fact]
    public async Task ConcurrentReadersSeeTheCurveForTheReportedIndex()
    {
        wizard.CurrentStep = "Summary";
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 250; i++)
            {
                session.SetProperty("SelectedRunIndex", JsonSerializer.SerializeToElement(i % 2));
            }
        });

        for (var i = 0; i < 100; i++)
        {
            var state = session.GetState();
            var index = (int)((Dictionary<string, object>)state["Values"])["SelectedRunIndex"];
            var label = ((Dictionary<string, object>)state["SelectedCurve"])["Label"];
            Assert.Equal(wizard.ResultSourcePaths[index], label);
        }

        await writer;
    }

    [Fact]
    public void SummaryUsesLoadedFoldersAndSerializesMissingFitsAsNull()
    {
        wizard.CurrentStep = "Summary";
        Assert.Throws<InvalidOperationException>(() => session.SetSourcePath(1, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.SetProperty("SelectedRunIndex", JsonSerializer.SerializeToElement(2)));
        session.SetProperty("SelectedRunIndex", JsonSerializer.SerializeToElement(1));
        var state = JsonSerializer.SerializeToElement(session.GetState());
        Assert.Equal("second", state.GetProperty("SourcePaths")[1].GetString());
        Assert.Equal("second", state.GetProperty("SelectedCurve").GetProperty("Label").GetString());
        var row = state.GetProperty("RunComparisons")[0];
        Assert.Equal(JsonValueKind.Null, row.GetProperty("ResultSigma").ValueKind);
        Assert.Equal(0, row.GetProperty("CurrentStars").GetInt32());
    }

    public void Dispose()
    {
        wizard.Finished.TrySetResult();
        session.DisposeCore();
    }
}
