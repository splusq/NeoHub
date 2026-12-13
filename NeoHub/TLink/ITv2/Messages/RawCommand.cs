using DSC.TLink.ITv2.Enumerations;
using DSC.TLink.Serialization;

namespace DSC.TLink.ITv2.Messages
{
    /// <summary>
    /// Any command, sent as a command id and a raw body, for working out undocumented messages
    /// from the Dev Console (for example <see cref="ITv2Command.ModuleControl_Virtual_Zone_Control"/>).
    /// <para>
    /// <b>Dev tooling only.</b> On the wire it is exactly what a typed message with that command
    /// would be: the command word, the command sequence, then <see cref="Payload"/> as-is. Replies
    /// are matched by <see cref="Command"/>, so the panel's response or Nack comes back as usual.
    /// It isn't registered with an <see cref="ITv2CommandAttribute"/>, so it never takes over the
    /// decoding of a command that has a typed message.
    /// </para>
    /// </summary>
    public record RawCommand : CommandMessageBase
    {
        /// <summary>The command id to send. Written as the command word, not as a body field.</summary>
        [IgnoreProperty]
        public ITv2Command Command { get; set; } = ITv2Command.ModuleControl_Virtual_Zone_Control;

        /// <summary>The body after the command sequence, sent as-is (e.g. <c>01 01</c> = partition 1).</summary>
        public byte[] Payload { get; init; } = [];
    }
}
