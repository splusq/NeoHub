using System.ComponentModel.DataAnnotations;
using DSC.TLink.ITv2;

namespace NeoHub.Services.Settings
{
    /// <summary>
    /// Application-level settings for user preferences and panel control options.
    /// Binds to the "Application" section in appsettings.json / userSettings.json
    /// </summary>
    [Display(Name = "Application Settings", Description = "User preferences and panel control options")]
    public class ApplicationSettings
    {
        public const string SectionName = "Application";

        /// <summary>
        /// TCP port for panel connections (default: 3072)
        /// </summary>
        [Display(
            Name = "Server Port",
            Description = "TCP port for panel connections",
            GroupName = "Network",
            Order = 10)]
        [Range(1, 65535)]
        public int ListenPort { get; set; } = ConnectionSettings.DefaultListenPort;

        /// <summary>
        /// Arm Night from Home Assistant / Homebridge with no entry delay, as the keypad's [*][9]
        /// does, so Delay zones alarm at once. Sends StayArmWithNoEntryDelay: a Neo rejects
        /// NightArmWithNoEntryDelay over ITv2, and turns a Stay arm with no entry delay into Night
        /// itself ("armed for night"). Home (plain Stay) and Away keep their entry delay.
        /// </summary>
        [Display(
            Name = "Night without entry delay",
            Description = "Arm Night from Home Assistant or Homebridge with no entry delay, so Delay zones alarm at once. Sends the panel's Stay-without-entry-delay arm, which the panel turns into Night. Home and Away keep their entry delay.",
            GroupName = "Arming",
            Order = 20)]
        public bool NightNoEntryDelay { get; set; }
    }
}
