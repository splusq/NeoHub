using System.Threading.Channels;
using DSC.TLink.ITv2;
using DSC.TLink.ITv2.Messages;
using DSC.TLink.ITv2.Sessions;
using NeoHub.Domain;

namespace NeoHub.Services.Handlers
{
    /// <summary>
    /// Keeps each partition's alarm and entry delay state current while a panel is connected.
    /// The panel has no notification known to say "in alarm", only the flags in its partition
    /// status, so this reads that status again whenever something suggests an alarm
    /// (<see cref="AlarmCheckNeeded"/>), and every <see cref="Interval"/> in case nothing did.
    /// It polls while disarmed too: 24-hour zones (fire, CO, panic) alarm in any state.
    /// </summary>
    public sealed class AlarmStatusMonitor : IPanelLifecycleObserver
    {
        /// <summary>The longest an alarm can go unnoticed when the panel answers promptly.</summary>
        public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

        private readonly IPanelSender _sender;
        private readonly IPanelStateService _state;
        private readonly ILogger<AlarmStatusMonitor> _logger;
        private readonly TimeProvider _time;

        public AlarmStatusMonitor(IPanelSender sender, IPanelStateService state, ILogger<AlarmStatusMonitor> logger, TimeProvider time)
        {
            _sender = sender;
            _state = state;
            _logger = logger;
            _time = time;
        }

        /// <summary>Starts watching in the background, until this connection ends.</summary>
        public Task OnLifecycleAsync(PanelLifecycleEvent e, CancellationToken cancellationToken)
        {
            if (e is SessionConnectedNotification connected)
                _ = WatchAsync(connected, cancellationToken);
            return Task.CompletedTask;
        }

        internal async Task WatchAsync(SessionConnectedNotification connected, CancellationToken cancellationToken)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connected.ConnectionLifetime);

            // One slot: any number of requests while a check runs means one more check after it.
            var checks = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
            using var feed = PanelChangeFeed.Start(_state, change =>
            {
                if (change is AlarmCheckNeeded needed && needed.SessionId == connected.SessionId)
                    checks.Writer.TryWrite(true);
            }, _logger);
            await using var timer = _time.CreateTimer(_ => checks.Writer.TryWrite(true), null, Interval, Interval);

            try
            {
                await foreach (var _ in checks.Reader.ReadAllAsync(stop.Token))
                {
                    try
                    {
                        await CheckAsync(connected, stop.Token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Alarm status check failed; trying again at the next one");
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        private async Task CheckAsync(SessionConnectedNotification connected, CancellationToken ct)
        {
            Guid? connection = connected.ConnectionId == Guid.Empty ? null : connected.ConnectionId;
            foreach (var partition in _state.GetPartitions(connected.SessionId).Keys.Order())
            {
                // Before the initial pull is done it is talking to the panel itself (and reads the
                // status); in programming mode the panel is busy and can't be armed.
                if (_state.GetSession(connected.SessionId) is not { IsInitialized: true, IsInProgrammingMode: false })
                    return;

                // Taken before the request: a live change after this point is newer than the reply.
                var requestedAt = _state.Version;
                var response = await _sender.Send(new SessionCommand
                {
                    SessionID = connected.SessionId,
                    MessageData = new CommandRequestMessage { Request = new ModulePartitionStatus { Partition = partition } },
                }, ct);

                // PanelSender has logged any failure. A reply without both flag bytes says nothing about alarms.
                if (response is { Success: true, MessageData: ModulePartitionStatus { PartitionStatus.Length: >= 2 } status }
                    && status.Partition == partition)
                {
                    await _state.DispatchAsync(new AlarmStatusRead(connected.SessionId, connection,
                        PanelReadings.Partition(status), requestedAt, _time.GetUtcNow()));
                }
            }
        }
    }
}
