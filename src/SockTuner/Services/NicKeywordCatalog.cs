using SockTuner.Models;

namespace SockTuner.Services;

/// <param name="Rejected">
/// The keyword is known to be unsafe to write, not merely risky. A rejected keyword stays visible
/// in the read-only inventory — hiding it would be less honest than explaining it — but it resolves
/// to <see cref="EvidenceLevel.Blocked"/> and the capability refuses to validate any value for it.
/// </param>
public sealed record NicKeywordProfile(
    TuningArea Areas,
    ChangeRisk Risk,
    string TradeOff,
    bool Rejected = false);

/// <summary>
/// Editorial metadata for NDIS advanced-property keywords: which tuning area they belong to,
/// how dangerous they are, and what the change costs. It never supplies values or ranges —
/// those come only from the driver. A keyword we have not characterised is reported as
/// high risk rather than silently treated as safe.
/// </summary>
public static class NicKeywordCatalog
{
    public static readonly NicKeywordProfile Unknown = new(
        TuningArea.Other,
        ChangeRisk.High,
        "Advertised by the driver but not yet characterised by SockTuner. Treat as experimental: "
        + "change one value at a time, measure, and roll back if behaviour changes.");

    private static readonly Dictionary<string, NicKeywordProfile> Profiles = Build();

    public static NicKeywordProfile For(string keyword) =>
        Profiles.TryGetValue(keyword, out var profile) ? profile : Unknown;

    public static bool IsCharacterised(string keyword) => Profiles.ContainsKey(keyword);

    /// <summary>Whether SockTuner refuses to write this keyword at all. See <see cref="NicKeywordProfile.Rejected"/>.</summary>
    public static bool IsRejected(string keyword) => For(keyword).Rejected;

    internal static IEnumerable<string> RejectedKeywords =>
        Profiles.Where(entry => entry.Value.Rejected).Select(entry => entry.Key);

    internal static int CharacterisedCount => Profiles.Count;

    private static Dictionary<string, NicKeywordProfile> Build()
    {
        var profiles = new Dictionary<string, NicKeywordProfile>(StringComparer.OrdinalIgnoreCase);

        void Add(TuningArea areas, ChangeRisk risk, string tradeOff, params string[] keywords)
        {
            foreach (var keyword in keywords)
            {
                profiles[keyword] = new NicKeywordProfile(areas, risk, tradeOff);
            }
        }

        // Keywords SockTuner will not write at any value. They remain visible in the read-only
        // inventory with the reason attached, because recognising a dangerous knob and explaining
        // it is more useful than pretending the driver never advertised it.
        void Reject(TuningArea areas, string reason, params string[] keywords)
        {
            foreach (var keyword in keywords)
            {
                profiles[keyword] = new NicKeywordProfile(areas, ChangeRisk.High, reason, Rejected: true);
            }
        }

        // ---- Interrupt and coalescing behaviour -------------------------------------------
        Add(TuningArea.Latency | TuningArea.Throughput, ChangeRisk.Medium,
            "Disabling moderation lowers best-case latency but raises interrupt rate and CPU use, "
            + "and can reduce peak throughput under load.",
            "*InterruptModeration");
        Add(TuningArea.Latency | TuningArea.Throughput, ChangeRisk.Medium,
            "A lower throttle rate reduces latency at the cost of CPU use; 'Off' can saturate a core "
            + "on a busy link.",
            "ITR");
        Add(TuningArea.Latency | TuningArea.Throughput, ChangeRisk.Medium,
            "Coalescing raises throughput and lowers CPU use, but adds receive-side latency.",
            "*RscIPv4", "*RscIPv6", "*PacketCoalescing");
        Add(TuningArea.Latency | TuningArea.Throughput, ChangeRisk.Medium,
            "RSS spreads receive processing across CPUs and queues. Disabling it can bottleneck one "
            + "CPU; changing the queue count can add scheduling and interrupt overhead.",
            "*RSS", "*NumRssQueues");

        // ---- Energy saving that costs latency ---------------------------------------------
        Add(TuningArea.Latency | TuningArea.Power, ChangeRisk.Medium,
            "Energy-efficient Ethernet saves power but adds wake-up latency and destabilises the link "
            + "with some switches.",
            "*EEE", "AdvancedEEE", "EEEMaxSupportSpeed", "EEELinkAdvertisement", "EnableGreenEthernet", "GreenEthernet", "GigaLite");
        Add(TuningArea.Latency | TuningArea.Power, ChangeRisk.Medium,
            "Power saving reduces idle draw but can add latency on the first packet after an idle period.",
            "PowerSavingMode", "*IdleRestriction", "LowPowerEnable", "*NicAutoPowerSaver", "*EnableDynamicPowerGating",
            "EnableConnectedPowerGating", "AutoPowerSaveModeEnabled", "ReduceSpeedOnPowerDown");
        Add(TuningArea.Latency | TuningArea.Power, ChangeRisk.Medium,
            "Selective suspend saves idle power but waking the adapter can add first-packet latency; "
            + "shorter idle timeouts increase how often that transition happens.",
            "*SelectiveSuspend", "*SSIdleTimeout");
        Add(TuningArea.Latency | TuningArea.Power, ChangeRisk.Medium,
            "Experimental Synez template. The live driver must advertise the exact value and its meaning; performance is not verified on this hardware.",
            "AutoDisableGigabit", "ULPMode", "SipsEnabled");
        Add(TuningArea.Wake | TuningArea.Power, ChangeRisk.High,
            "Experimental Synez template. Disabling power-management events may disable wake-on-LAN; deliberately excluded from the gaming presets.",
            "EnablePME");

        // ---- Offloads ----------------------------------------------------------------------
        Add(TuningArea.Throughput, ChangeRisk.Medium,
            "Offload frees CPU and normally raises throughput. Disabling it is a diagnostic step, "
            + "not an optimisation.",
            "*IPChecksumOffloadIPv4", "*TCPChecksumOffloadIPv4", "*TCPChecksumOffloadIPv6",
            "*UDPChecksumOffloadIPv4", "*UDPChecksumOffloadIPv6", "*LsoV2IPv4", "*LsoV2IPv6",
            "*LsoV1IPv4", "*UsoIPv4", "*UsoIPv6");

        // ---- Buffers and flow control ------------------------------------------------------
        Add(TuningArea.Throughput | TuningArea.Latency, ChangeRisk.Medium,
            "More descriptors absorb bursts and reduce drops, but add queueing delay and pin more memory.",
            "*ReceiveBuffers", "*TransmitBuffers");
        Add(TuningArea.Throughput | TuningArea.Latency, ChangeRisk.Medium,
            "802.3x pause frames prevent drops but propagate congestion upstream and can add "
            + "head-of-line blocking delay.",
            "*FlowControl");

        // ---- Link-level settings that can sever connectivity -------------------------------
        Add(TuningArea.Throughput, ChangeRisk.High,
            "Forcing speed or duplex can drop the link or create a duplex mismatch that only shows up "
            + "as loss under load. Auto-negotiation is normally correct.",
            "*SpeedDuplex");
        Add(TuningArea.Throughput, ChangeRisk.High,
            "Every device on the path must accept the same frame size; a mismatch silently discards "
            + "large packets while small ones keep working.",
            "*JumboPacket", "JumboPacket");

        Add(TuningArea.Throughput, ChangeRisk.High,
            "Forcing master/slave roles or changing how the link negotiates can leave a gigabit link down or "
            + "stuck at a lower speed against some switches. Auto-negotiation is normally correct.",
            "MasterSlave", "LinkNegotiationProcess", "WaitAutoNegComplete");
        Add(TuningArea.Other, ChangeRisk.Low,
            "Timestamping, frame spacing and link-event logging serve diagnostics and timing-sensitive protocols; "
            + "they do not change latency or throughput for games.",
            "*PtpHardwareTimestamp", "*SoftwareTimestamp", "AdaptiveIFS", "LogLinkStateEvent");

        // ---- VLAN and identity -------------------------------------------------------------
        Add(TuningArea.Vlan, ChangeRisk.Medium,
            "Disabling tagging drops 802.1p priority and VLAN membership on a trunked link.",
            "*PriorityVLANTag", "*PriorityVlanTag");
        Add(TuningArea.Vlan, ChangeRisk.High,
            "A wrong VLAN ID removes the adapter from its network.",
            "RegVlanid", "VLAN_ID");
        Add(TuningArea.Identity, ChangeRisk.High,
            "Overriding the hardware MAC address can break DHCP reservations, port security, and "
            + "licence activation.",
            "NetworkAddress");
        Add(TuningArea.Identity | TuningArea.Throughput, ChangeRisk.High,
            "An MTU above the path minimum causes silent black-holing of large packets.",
            "MTU");

        // ---- Wake and power-management offloads --------------------------------------------
        Add(TuningArea.Wake | TuningArea.Power, ChangeRisk.Low,
            "Affects wake-on-LAN behaviour only; no effect on active latency or throughput.",
            "*WakeOnMagicPacket", "*WakeOnPattern", "*ModernStandbyWoLMagicPacket", "WakeOnPattern",
            "WakeOnMagicPacketFromS5", "S5WakeOnLan", "DisableWakeOnMagic", "DisableWakeOnPattern", "WakeOnLinkChange", "WakeOnLink");
        Add(TuningArea.Wake | TuningArea.Power, ChangeRisk.Medium,
            "Reducing link speed at shutdown saves power but can prevent wake-on-LAN on some switches.",
            "WolShutdownLinkSpeed", "WolLinkSpeed");
        Add(TuningArea.Power | TuningArea.Wake, ChangeRisk.Low,
            "Lets the NIC answer ARP/NS and rekey while the system sleeps; disabling it wakes the CPU "
            + "more often.",
            "*PMARPOffload", "*PMNSOffload", "PMARPOffload", "PMNSOffload",
            "*PMWiFiRekeyOffload", "PMWiFiRekeyOffload", "DisableARPOffload", "DisableGTKRekey");
        Add(TuningArea.Power, ChangeRisk.Medium,
            "Controls whether the device sleeps while the link is down.",
            "*DeviceSleepOnDisconnect");

        // ---- Wi-Fi radio ------------------------------------------------------------------
        Add(TuningArea.WiFiRadio, ChangeRisk.Medium,
            "Restricting the band can improve stability but removes faster channels and may disconnect "
            + "if the preferred band is unavailable.",
            "BandSelection", "PreferBand", "PreferredBand", "RoamingPreferredBandType", "Is6GhzBandSupported");
        Add(TuningArea.WiFiRadio | TuningArea.Throughput, ChangeRisk.High,
            "Narrowing channel width reduces interference but caps throughput; widening it can make the "
            + "link unusable in a crowded environment.",
            "BWSelection24G", "BWSelection5G", "BWSelection6G", "ChannelWidth24", "ChannelWidth52", "ChannelWidth6",
            "WifiBandwidth_phy0");
        Add(TuningArea.WiFiRadio, ChangeRisk.Medium,
            "More aggressive roaming switches access points sooner, which helps while moving and causes "
            + "needless disconnects while stationary.",
            "RoamAggressiveness", "RegRoamLevel", "RoamNeedIndicateTh", "RoamIndicateTh");
        Add(TuningArea.WiFiRadio | TuningArea.Power, ChangeRisk.High,
            "Transmit power is regulatory-constrained; raising it may be unlawful and increases "
            + "interference and heat.",
            "TxPowerLevel", "IbssTxPower");
        Add(TuningArea.WiFiRadio, ChangeRisk.High,
            "Restricting the PHY mode can disconnect the adapter if the access point does not offer the "
            + "selected standard.",
            "CurrPhyMode", "WirelessMode", "IEEE11nMode", "WifiProtocol_2g", "WifiProtocol_5g",
            "WifiProtocol_6G");
        Add(TuningArea.WiFiRadio | TuningArea.Throughput, ChangeRisk.Medium,
            "Frame aggregation raises throughput and adds a little latency and retransmission cost.",
            "AMSDURx", "AMSDUTx", "ThroughputBoosterEnabled");
        Add(TuningArea.WiFiRadio | TuningArea.Power, ChangeRisk.Medium,
            "Radio power-save modes trade a little latency for battery life.",
            "MIMOPowerSaveMode", "UAPSDSupport", "uAPSDSupport");
        Add(TuningArea.WiFiRadio, ChangeRisk.Medium,
            "Affects medium access and beacon behaviour; changes interoperability with some access points.",
            "CtsToItself", "PreambleMode", "FatChannelIntolerant", "Dot11dEnable", "MCCSup",
            "AH_BcnIntv", "WfdGOOperatingChannel");
        Add(TuningArea.WiFiRadio | TuningArea.Identity, ChangeRisk.Medium,
            "MAC randomisation improves privacy but breaks MAC-based network access control.",
            "SupportMACRandom");
        Add(TuningArea.WiFiRadio, ChangeRisk.Medium,
            "Uses channel load when selecting an access point and can change which access point the adapter joins.",
            "EnableChLoad4ApSelection");
        Add(TuningArea.WiFiRadio, ChangeRisk.Medium,
            "Changes concurrent Wi-Fi operation, including hotspot use. It can affect connectivity when sharing the radio.",
            "MultiChannelFcsMode");
        Add(TuningArea.WiFiRadio | TuningArea.Power, ChangeRisk.Medium,
            "Lets the Wi-Fi radio sense a person nearby for wake-on-approach and walk-away lock. Disabling it can "
            + "stop those features; it is not a verified latency or throughput control.",
            "HumanProximityDetection");

        // ---- Refused: undocumented, or a blast radius no measurement justifies ---------------
        Reject(TuningArea.Other,
            "Undocumented vendor bitmask with no published meaning. A value valid on one silicon "
            + "revision is undefined behaviour on another, so there is no safe value to offer.",
            "HwOption", "HwOptionV2", "HwOptionV3");
        Reject(TuningArea.Latency,
            "Busy-polls the adapter from a driver thread. It can hold a CPU core at full utilisation, "
            + "raising power, heat and DPC latency for every other device — it trades a whole core for "
            + "receive latency.",
            "ThreadPoll");
        Reject(TuningArea.Other,
            "Suppresses PHY reset. It can wedge link renegotiation after a cable or speed change, with "
            + "a driver reinstall as the recovery path.",
            "DisablePhyReset");
        Reject(TuningArea.Power | TuningArea.Wake,
            "One opaque bitmask covering the Device Manager power-management and wake checkboxes. The "
            + "individual standardised power keywords express the same intent legibly and reversibly.",
            "PnPCapabilities");
        Reject(TuningArea.Other,
            "Silently discards legitimate fragmented traffic. That is a correctness change, not a "
            + "latency control.",
            "DropHighlyFragmentedPacket");
        Reject(TuningArea.Other,
            "Vendor option whose meaning is not published (seen on the ASIX AX88179 USB adapter). With no "
            + "documented effect there is no value SockTuner can honestly call safe.",
            "AutoDetach", "IMR", "MaskTimer");

        return profiles;
    }
}
