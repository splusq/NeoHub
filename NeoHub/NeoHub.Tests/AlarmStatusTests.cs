using System.Threading.Channels;
using DSC.TLink.ITv2;
using DSC.TLink.ITv2.Enumerations;
using DSC.TLink.ITv2.Messages;
using DSC.TLink.ITv2.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NeoHub.Api.WebSocket;
using NeoHub.Api.WebSocket.Models;
using NeoHub.Domain;
using NeoHub.Services.Handlers;
using NeoHub.Services.Models;

namespace NeoHub.Tests;

/// <summary>Alarms and entry delays reach the partition's status while the panel stays connected.</summary>
public class AlarmStatusReducerTests
{
    private const string Panel = "200000000001";
    private static readonly Guid A = new("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset T = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static PanelStoreState Run(PanelStoreState state, params PanelEvent[] events)
        => events.Aggregate(state, (s, e) => PanelReducer.Apply(s, e).State);

    private static MessageReceived Msg(IMessageData m) => new(Panel, A, m, T);
    private static MessageReceived Arm(ArmingMode mode) => Msg(new NotificationArmDisarm { Partition = 1, ArmMode = mode });
    private static PanelStoreState Armed(ArmingMode mode = ArmingMode.AwayArm)
        => Run(PanelStoreState.Empty, new SessionStarted(Panel, A, T), Arm(mode));
    private static AlarmStatusRead Read(PanelStoreState at, PartitionStatus status, bool exitDelay = false)
        => new(Panel, A, new PartitionReading(1, status, false, exitDelay), at.Version, T);
    private static PartitionStatus Status(PanelStoreState s) => s.Sessions[Panel].Partitions[1].Status;

    private static readonly NotificationPartitionReadyStatus NotReady = new()
    {
        PartitionNumber = 1,
        Status = NotificationPartitionReadyStatus.PartitionReadyStatusEnum.NotReadyToArm,
    };

    [Fact]
    public void EntryDelayThenAlarmThenDisarm_EachReachesClients()
    {
        var state = Armed(ArmingMode.NightArm);
        var sent = new List<PartitionStatus>();
        void Apply(PanelEvent e)
        {
            var (next, changes) = PanelReducer.Apply(state, e);
            state = next;
            sent.AddRange(changes.Select(c => WebSocketMessages.For(c, T.UtcDateTime))
                .OfType<WebSocketMessages.Broadcast.Send>().Select(b => b.Message)
                .OfType<PartitionUpdateMessage>().Select(m => m.Status));
        }

        Apply(Read(state, PartitionStatus.Pending));
        Apply(Read(state, PartitionStatus.Triggered));
        Apply(Read(state, PartitionStatus.Triggered));   // still in alarm: not sent again
        Apply(Arm(ArmingMode.Disarm));

        Assert.Equal([PartitionStatus.Pending, PartitionStatus.Triggered, PartitionStatus.Disarmed], sent);
    }

    [Fact]
    public void AlarmWhileDisarmed_IsTriggered()   // 24-hour zones
    {
        var state = Armed(ArmingMode.Disarm);
        Assert.Equal(PartitionStatus.Triggered, Status(Run(state, Read(state, PartitionStatus.Triggered))));
    }

    [Fact]
    public void AlarmDuringExitDelay_IsNotHiddenByIt()
    {
        var state = Run(Armed(), Msg(new NotificationExitDelay
        {
            Partition = 1, DurationInSeconds = 60, DelayFlags = NotificationExitDelay.ExitDelayFlags.ExitDelayActive,
        }));
        state = Run(state, Read(state, PartitionStatus.Triggered, exitDelay: true));
        Assert.Equal(PartitionStatus.Triggered, state.Sessions[Panel].Partitions[1].EffectiveStatusAt(T.UtcDateTime));
    }

    [Fact]
    public void AlarmOver_GoesBackToWhatThePanelReports()
    {
        var state = Armed();
        state = Run(state, Read(state, PartitionStatus.Triggered));
        Assert.Equal(PartitionStatus.ArmedAway, Status(Run(state, Read(state, PartitionStatus.ArmedAway))));
    }

    [Fact]
    public void ReadRequestedBeforeADisarm_DoesNotBringTheAlarmBack()
    {
        var before = Armed();
        var state = Run(before, Read(before, PartitionStatus.Triggered), Arm(ArmingMode.Disarm), Read(before, PartitionStatus.Triggered));
        Assert.Equal(PartitionStatus.Disarmed, Status(state));
    }

    [Fact]
    public void ReadWithoutAlarm_ChangesNothing()
    {
        var state = Armed(ArmingMode.NightArm);
        var (next, changes) = PanelReducer.Apply(state, Read(state, PartitionStatus.ArmedHome));
        Assert.Equal(PartitionStatus.ArmedNight, Status(next));
        Assert.Empty(changes);
    }

    [Theory]
    [InlineData(PartitionStatus.Triggered)]
    [InlineData(PartitionStatus.Pending)]
    public void NotReadyNotification_DoesNotEndAnAlarmOrEntryDelay(PartitionStatus status)
    {
        var state = Armed();
        state = Run(state, Read(state, status));
        var (next, changes) = PanelReducer.Apply(state, Msg(NotReady));
        Assert.Equal(status, Status(next));
        Assert.Contains(changes, c => c is AlarmCheckNeeded);
    }

    /// <summary>Entry delay payload as captured from the panel; the rest have unknown layouts, so any payload must do.</summary>
    [Theory]
    [InlineData(ITv2Command.Notification_Entry_Delay, new byte[] { 1, 1, 1, 1, 0x1E })]
    [InlineData(ITv2Command.Notification_Partition_Audible_Bell, new byte[] { 1, 1, 1 })]
    [InlineData(ITv2Command.Notification_Partition_Alarm_Memory, new byte[] { })]
    [InlineData(ITv2Command.Notification_Any_Life_Safety_Communicable_Event, new byte[] { 9, 9, 9, 9 })]
    [InlineData(ITv2Command.ModuleStatus_Zone_Alarm_Status, new byte[] { 1 })]
    public void AlarmMessages_AskForACheck(ITv2Command command, byte[] payload)
    {
        var (_, changes) = PanelReducer.Apply(Armed(), Msg(MessageFactory.DeserializeMessage(command, payload)));
        Assert.Contains(changes, c => c is AlarmCheckNeeded);
    }

    [Theory]
    [InlineData(ArmingMode.AwayArm, true)]
    [InlineData(ArmingMode.Disarm, false)]
    public void ZoneOpening_AsksForACheckOnlyWhileArmed(ArmingMode mode, bool expected)
    {
        var (_, changes) = PanelReducer.Apply(Armed(mode), Msg(new NotificationLifestyleZoneStatus
        {
            ZoneNumber = 4, Status = NotificationLifestyleZoneStatus.LifeStyleZoneStatusCode.Open,
        }));
        Assert.Equal(expected, changes.Any(c => c is AlarmCheckNeeded));
    }
}

public class AlarmStatusMonitorTests : IAsyncLifetime
{
    private const string Panel = "200000000001";
    private static readonly Guid A = new("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset T = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly PanelStore _store = new(NullLogger<PanelStore>.Instance);
    private readonly FakeTimeProvider _time = new(T);
    private readonly FakePanel _panel = new();
    private readonly CancellationTokenSource _connection = new();
    private Task _watching = Task.CompletedTask;
    private IPanelMessageSink Sink => _store;

    public async Task InitializeAsync()
    {
        Sink.Started(Panel, A, T);
        Accept(new NotificationArmDisarm { Partition = 1, ArmMode = ArmingMode.AwayArm });
        await _store.DispatchAsync(new InitialPullFinished(Panel, A, Completed: true)).WaitAsync(Guard);
        _watching = new AlarmStatusMonitor(_panel, _store, NullLogger<AlarmStatusMonitor>.Instance, _time)
            .WatchAsync(new SessionConnectedNotification(Panel, _connection.Token, A), CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        _connection.Cancel();
        await _watching.WaitAsync(Guard);
        await _store.DisposeAsync();
    }

    private void Accept(IMessageData m) => Sink.Accept(new PanelMessage(Panel, A, m, T));

    private async Task WaitForStatus(PartitionStatus status)
    {
        using var guard = new CancellationTokenSource(Guard, TimeProvider.System);
        using var changes = _store.Subscribe();
        await foreach (var _ in changes.Changes.ReadAllAsync(guard.Token))
            if (_store.GetPartition(Panel, 1)!.Status == status)
                return;
    }

    [Fact]
    public async Task Alarm_IsFoundByTheTimer_WithNoMessageFromThePanel()
    {
        _panel.Flags = [0x05, 0x01];   // armed away, in alarm
        _time.Advance(AlarmStatusMonitor.Interval);
        await WaitForStatus(PartitionStatus.Triggered);
    }

    [Fact]
    public async Task EntryDelayMessage_IsFollowedUpAtOnce()
    {
        _panel.Flags = [0x45, 0x00];   // armed away, entry delay
        // The feed subscribes in the background: repeat until it is listening. No time passes.
        using var guard = new CancellationTokenSource(Guard, TimeProvider.System);
        var pending = WaitForStatus(PartitionStatus.Pending);
        while (!pending.IsCompleted)
        {
            guard.Token.ThrowIfCancellationRequested();
            Accept(new NotificationEntryDelay());
            await Task.Yield();
        }
        await pending;
    }

    [Fact]
    public async Task RefusedRead_KeepsTheStatus_AndTheNextCheckStillRuns()
    {
        _panel.Refuse = true;
        _time.Advance(AlarmStatusMonitor.Interval);
        await _panel.Asked.ReadAsync().AsTask().WaitAsync(Guard);
        Assert.Equal(PartitionStatus.ArmedAway, _store.GetPartition(Panel, 1)!.Status);

        _panel.Refuse = false;
        _panel.Flags = [0x05, 0x01];
        _time.Advance(AlarmStatusMonitor.Interval);
        await WaitForStatus(PartitionStatus.Triggered);
    }

    [Fact]
    public async Task StopsWhenTheConnectionEnds()
    {
        _connection.Cancel();
        await _watching.WaitAsync(Guard);
        _time.Advance(AlarmStatusMonitor.Interval);
        Assert.False(_panel.Asked.TryRead(out _));
    }

    private sealed class FakePanel : IPanelSender
    {
        private readonly Channel<bool> _asked = Channel.CreateUnbounded<bool>();
        public ChannelReader<bool> Asked => _asked.Reader;
        public byte[] Flags { get; set; } = [0x05, 0x00];
        public bool Refuse { get; set; }

        public Task<SessionResponse> Send(SessionCommand command, CancellationToken cancellationToken = default)
        {
            var request = Assert.IsType<ModulePartitionStatus>(Assert.IsType<CommandRequestMessage>(command.MessageData).Request);
            var response = Refuse
                ? new SessionResponse { Success = false, ErrorMessage = "refused" }
                : new SessionResponse { Success = true, MessageData = new ModulePartitionStatus { Partition = request.Partition, PartitionStatus = Flags } };
            _asked.Writer.TryWrite(true);
            return Task.FromResult(response);
        }
    }
}
