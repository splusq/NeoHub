using DSC.TLink.ITv2.Enumerations;

namespace DSC.TLink.ITv2.Messages
{
    /// <summary>
    /// A notification that a partition's alarm or entry delay state may have changed. The payload is
    /// kept as raw bytes: these layouts are undocumented, so they are only a hint to read the
    /// partition status (0x0812), which has known alarm and entry delay flags.
    /// </summary>
    public interface IAlarmNotification : IMessageData
    {
        byte[] Payload { get; }
    }

    /// <summary>Seen from a Neo as 01-01-01-01-1E when a 30 s entry delay started on partition 1.</summary>
    [ITv2Command(ITv2Command.Notification_Entry_Delay)]
    public record NotificationEntryDelay : IAlarmNotification
    {
        public byte[] Payload { get; init; } = Array.Empty<byte>();
    }

    [ITv2Command(ITv2Command.Notification_Partition_Audible_Bell)]
    public record NotificationPartitionAudibleBell : IAlarmNotification
    {
        public byte[] Payload { get; init; } = Array.Empty<byte>();
    }

    [ITv2Command(ITv2Command.Notification_Partition_Alarm_Memory)]
    public record NotificationPartitionAlarmMemory : IAlarmNotification
    {
        public byte[] Payload { get; init; } = Array.Empty<byte>();
    }

    [ITv2Command(ITv2Command.Notification_Any_Life_Safety_Communicable_Event)]
    public record NotificationLifeSafetyEvent : IAlarmNotification
    {
        public byte[] Payload { get; init; } = Array.Empty<byte>();
    }

    [ITv2Command(ITv2Command.ModuleStatus_Zone_Alarm_Status)]
    public record ModuleZoneAlarmStatus : IAlarmNotification
    {
        public byte[] Payload { get; init; } = Array.Empty<byte>();
    }
}
