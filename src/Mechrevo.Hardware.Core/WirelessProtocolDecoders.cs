using System.Collections.Concurrent;
using System.Text;
using Mechrevo.Contracts;

namespace Mechrevo.Hardware.Core;

public enum UsbWirelessProtocolKind
{
    NoneL1Only = 0,
    LogitechHidpp20 = 1,
    RazerPower90 = 2,
    Compx17Byte = 3,
    AsusRog64 = 4,
    CorsairBragi64 = 5,
    CorsairVoid = 6,
    SteelSeriesMouseKb = 7,
    SteelSeriesHeadset = 8,
    HyperXHaste2 = 9,
    HyperXAlpha = 10,
    HyperXCloud3 = 11,
    RapooPassive07 = 12,
    GloriousPassive06 = 13,
    ZowieDwCw = 14,
    EndgameGear = 15,
    MchoseKeyboard83 = 16,
    KeychronQmkA4 = 17,
    GenericKeyboardFeature64 = 18,
    XboxXInput = 19,
    SonyDualShock4 = 20,
    SonyDualSense = 21
}

public sealed record KnownUsbWirelessProfile(
    ushort VendorId,
    ushort ProductId,
    string Brand,
    string DefaultModelName,
    BluetoothDeviceCategory DefaultCategory,
    BluetoothTransportKind TransportKind,
    UsbWirelessProtocolKind Protocol,
    bool SupportsMultiSlot = false,
    byte ProtocolHint = 0);

public sealed record DecodedBatteryTelemetry(
    int? BatteryPercent,
    bool IsCharging,
    bool? IsOnline = null,
    int? VoltageMv = null,
    int? SignalDbm = null,
    string SourceTag = "");

/// <summary>
/// Pure, deterministic wireless receiver classifier, 12-family verified open-source protocol
/// catalog &amp; byte-level packet builders/decoders, and conflict circuit breaker (ADR-0011).
/// </summary>
public static class WirelessProtocolDecoders
{
    public const ushort VidLogitech = 0x046D;
    public const ushort VidRazer = 0x1532;
    public const ushort VidAsus = 0x0B05;
    public const ushort VidCorsair = 0x1B1C;
    public const ushort VidSteelSeries = 0x1038;
    public const ushort VidHpHyperX = 0x03F0;
    public const ushort VidKingstonHyperX = 0x0951;
    public const ushort VidRapoo = 0x24AE;
    public const ushort VidBenqZowie = 0x04A5;
    public const ushort VidEndgameGear = 0x3367;
    public const ushort VidKeychron = 0x3434;
    public const ushort VidMicrosoft = 0x045E;
    public const ushort VidSony = 0x054C;
    public const ushort VidGlorious = 0x258A;
    public const ushort VidPixArtGlorious = 0x093A;
    public const ushort VidCompx = 0x3554;
    public const ushort VidPulsar = 0x3710;
    public const ushort VidPulsarLegacy = 0x25A7;
    public const ushort VidLamzu = 0x373E;
    public const ushort VidAtkVgn = 0x373B;
    public const ushort VidDarmoshark = 0x248A;
    public const ushort VidMchose = 0x3738;
    public const ushort VidAkkoMonsGeek = 0x3151;
    public const ushort VidNuPhy = 0x19F5;
    public const ushort VidNearLinkHuawei = 0x12D1;

    private static readonly Dictionary<(ushort Vid, ushort Pid), KnownUsbWirelessProfile> ExactCatalog = BuildExactCatalog();

    private static Dictionary<(ushort Vid, ushort Pid), KnownUsbWirelessProfile> BuildExactCatalog()
    {
        var items = new KnownUsbWirelessProfile[]
        {
            // 1. Logitech LIGHTSPEED / Bolt / Unifying / Headsets (HID++ 2.0)
            new(VidLogitech, 0xC52B, "Logitech", "Logitech Unifying Receiver", BluetoothDeviceCategory.Generic, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: true),
            new(VidLogitech, 0xC52F, "Logitech", "Logitech Nano Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: false),
            new(VidLogitech, 0xC532, "Logitech", "Logitech Unifying Receiver", BluetoothDeviceCategory.Generic, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: true),
            new(VidLogitech, 0xC537, "Logitech", "Logitech 2.4G Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: false),
            new(VidLogitech, 0xC539, "Logitech", "Logitech LIGHTSPEED Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: false),
            new(VidLogitech, 0xC53A, "Logitech", "Logitech LIGHTSPEED Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: false),
            new(VidLogitech, 0xC53D, "Logitech", "Logitech LIGHTSPEED Receiver", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: false),
            new(VidLogitech, 0xC53F, "Logitech", "Logitech LIGHTSPEED Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: false),
            new(VidLogitech, 0xC541, "Logitech", "Logitech LIGHTSPEED Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: false),
            new(VidLogitech, 0xC545, "Logitech", "Logitech LIGHTSPEED Receiver", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: false),
            new(VidLogitech, 0xC547, "Logitech", "Logitech LIGHTSPEED Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: true),
            new(VidLogitech, 0xC548, "Logitech", "Logi Bolt Receiver", BluetoothDeviceCategory.Generic, BluetoothTransportKind.UsbWirelessBolt, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: true),
            new(VidLogitech, 0xC54D, "Logitech", "Logitech PRO LIGHTSPEED Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: true),
            new(VidLogitech, 0xC551, "Logitech", "Logitech LIGHTSPEED Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: true),
            new(VidLogitech, 0xC554, "Logitech", "Logitech LIGHTSPEED Receiver", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, SupportsMultiSlot: true),
            new(VidLogitech, 0x0A66, "Logitech", "G533 Wireless Headset", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, ProtocolHint: 0xFF),
            new(VidLogitech, 0x0A89, "Logitech", "G935 Wireless Headset", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, ProtocolHint: 0xFF),
            new(VidLogitech, 0x0AB5, "Logitech", "G733 LIGHTSPEED Headset", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, ProtocolHint: 0xFF),
            new(VidLogitech, 0x0ABA, "Logitech", "G PRO X Wireless Headset", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, ProtocolHint: 0xFF),
            new(VidLogitech, 0x0AC4, "Logitech", "G535 LIGHTSPEED Headset", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, ProtocolHint: 0xFF),
            new(VidLogitech, 0x0AD8, "Logitech", "G435 LIGHTSPEED Headset", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, ProtocolHint: 0xFF),
            new(VidLogitech, 0x0AF7, "Logitech", "G PRO X 2 LIGHTSPEED", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.LogitechHidpp20, ProtocolHint: 0xFF),

            // 2. Razer Wireless 2.4G / HyperSpeed (90-byte Power Class 0x07; ProtocolHint = transactionId)
            new(VidRazer, 0x007B, "Razer", "Razer Viper Ultimate", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x3F),
            new(VidRazer, 0x007D, "Razer", "Razer DeathAdder V2 Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x3F),
            new(VidRazer, 0x0083, "Razer", "Razer Basilisk X HyperSpeed", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x0088, "Razer", "Razer Basilisk Ultimate", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x3F),
            new(VidRazer, 0x0090, "Razer", "Razer Naga Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x0094, "Razer", "Razer Orochi V2", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x009A, "Razer", "Razer Pro Click Mini", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00A6, "Razer", "Razer Viper V2 Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00A8, "Razer", "Razer Naga V2 Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00AB, "Razer", "Razer Basilisk V3 Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00B0, "Razer", "Razer Cobra Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00B3, "Razer", "Razer HyperPolling Dongle", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00B4, "Razer", "Razer Naga V2 HyperSpeed", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00B7, "Razer", "Razer DeathAdder V3 Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00B8, "Razer", "Razer HyperPolling Dongle", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00C0, "Razer", "Razer Viper V3 Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00C1, "Razer", "Razer Viper V3 Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00C3, "Razer", "Razer DeathAdder V3 HyperSpeed", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x00CC, "Razer", "Razer Basilisk V3 Pro 35K", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x1F),
            new(VidRazer, 0x0258, "Razer", "Razer BlackWidow V3 Mini", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x9F),
            new(VidRazer, 0x025B, "Razer", "Razer BlackWidow V3 Pro", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x9F),
            new(VidRazer, 0x0265, "Razer", "Razer Pro Type Ultra", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x9F),
            new(VidRazer, 0x0271, "Razer", "Razer BlackWidow V3 Mini HyperSpeed", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x9F),
            new(VidRazer, 0x0290, "Razer", "Razer DeathStalker V2 Pro", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x9F),
            new(VidRazer, 0x0296, "Razer", "Razer DeathStalker V2 Pro TKL", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x9F),
            new(VidRazer, 0x0528, "Razer", "Razer BlackShark V2 Pro", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x3F),
            new(VidRazer, 0x0532, "Razer", "Razer Barracuda X", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x3F),
            new(VidRazer, 0x053C, "Razer", "Razer Barracuda Pro", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x3F),
            new(VidRazer, 0x0546, "Razer", "Razer Barracuda X (2022)", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x3F),
            new(VidRazer, 0x0555, "Razer", "Razer BlackShark V2 Pro (2023)", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x3F),
            new(VidRazer, 0x0562, "Razer", "Razer BlackShark V2 HyperSpeed", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.RazerPower90, ProtocolHint: 0x3F),

            // 3. ASUS ROG Wireless Mice / Keyboards / Omni Receiver
            new(VidAsus, 0x1ACE, "ASUS ROG", "ROG Omni Receiver", BluetoothDeviceCategory.Generic, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64, SupportsMultiSlot: true),
            new(VidAsus, 0x1A85, "ASUS ROG", "ROG Azoth Wireless", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1B14, "ASUS ROG", "ROG Azoth Extreme", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x193E, "ASUS ROG", "ROG Falchion Wireless", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1AF5, "ASUS ROG", "ROG Falchion RX Low Profile", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1AB8, "ASUS ROG", "ROG Strix Scope II 96 Wireless", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x196C, "ASUS ROG", "ROG Claymore II Wireless", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1A97, "ASUS ROG", "ROG Harpe Ace Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1B20, "ASUS ROG", "ROG Harpe Ace Extreme", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x197F, "ASUS ROG", "ROG Gladius III Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1A72, "ASUS ROG", "ROG Gladius III AimPoint", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1960, "ASUS ROG", "ROG Keris Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1B18, "ASUS ROG", "ROG Keris II Ace", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x18E5, "ASUS ROG", "ROG Chakram Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1A1A, "ASUS ROG", "ROG Chakram X Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1979, "ASUS ROG", "ROG Spatha X Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),
            new(VidAsus, 0x1AD5, "ASUS ROG", "ROG Strix Impact III Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.AsusRog64),

            // 4. Corsair Bragi / Slipstream & VOID
            new(VidCorsair, 0x1B65, "Corsair", "Corsair Slipstream Receiver", BluetoothDeviceCategory.Generic, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64, SupportsMultiSlot: true),
            new(VidCorsair, 0x1B66, "Corsair", "Corsair Slipstream Receiver", BluetoothDeviceCategory.Generic, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64, SupportsMultiSlot: true),
            new(VidCorsair, 0x1B7A, "Corsair", "Corsair Slipstream Multipoint", BluetoothDeviceCategory.Generic, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64, SupportsMultiSlot: true),
            new(VidCorsair, 0x1B94, "Corsair", "Corsair Slipstream Receiver", BluetoothDeviceCategory.Generic, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64, SupportsMultiSlot: true),
            new(VidCorsair, 0x1BA6, "Corsair", "Corsair Slipstream Receiver", BluetoothDeviceCategory.Generic, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64, SupportsMultiSlot: true),
            new(VidCorsair, 0x1B4B, "Corsair", "Corsair Dark Core Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x1B4C, "Corsair", "Corsair Ironclaw Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x1B5E, "Corsair", "Corsair Harpoon Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x1B80, "Corsair", "Corsair Dark Core RGB Pro", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x1B93, "Corsair", "Corsair Katar Pro Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x1B62, "Corsair", "Corsair K57 RGB Wireless", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x1B96, "Corsair", "Corsair K70 PRO MINI Wireless", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x1BAC, "Corsair", "Corsair K100 AIR Wireless", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x0A3E, "Corsair", "Corsair Virtuoso Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x0A42, "Corsair", "Corsair Virtuoso SE Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x0A6B, "Corsair", "Corsair HS80 RGB Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairBragi64),
            new(VidCorsair, 0x0A14, "Corsair", "Corsair VOID Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairVoid),
            new(VidCorsair, 0x0A2B, "Corsair", "Corsair VOID Pro Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairVoid),
            new(VidCorsair, 0x0A55, "Corsair", "Corsair VOID Elite Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.CorsairVoid),

            // 5. SteelSeries Wireless Mice / Keyboards / Headsets
            new(VidSteelSeries, 0x1830, "SteelSeries", "SteelSeries Rival 3 Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesMouseKb, ProtocolHint: 0x92),
            new(VidSteelSeries, 0x1838, "SteelSeries", "SteelSeries Aerox 3 Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesMouseKb, ProtocolHint: 0xD2),
            new(VidSteelSeries, 0x1840, "SteelSeries", "SteelSeries Prime Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesMouseKb, ProtocolHint: 0x92),
            new(VidSteelSeries, 0x184C, "SteelSeries", "SteelSeries Prime Mini Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesMouseKb, ProtocolHint: 0x92),
            new(VidSteelSeries, 0x1852, "SteelSeries", "SteelSeries Aerox 5 Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesMouseKb, ProtocolHint: 0xD2),
            new(VidSteelSeries, 0x1856, "SteelSeries", "SteelSeries Aerox 9 Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesMouseKb, ProtocolHint: 0xD2),
            new(VidSteelSeries, 0x1626, "SteelSeries", "SteelSeries Apex Pro Mini Wireless", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesMouseKb, ProtocolHint: 0xD2),
            new(VidSteelSeries, 0x1628, "SteelSeries", "SteelSeries Apex Pro TKL Wireless", BluetoothDeviceCategory.Keyboard, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesMouseKb, ProtocolHint: 0xD2),
            new(VidSteelSeries, 0x1260, "SteelSeries", "SteelSeries Arctis 7 Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesHeadset, ProtocolHint: 0x18),
            new(VidSteelSeries, 0x12AD, "SteelSeries", "SteelSeries Arctis 7 (2019)", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesHeadset, ProtocolHint: 0x18),
            new(VidSteelSeries, 0x12B3, "SteelSeries", "SteelSeries Arctis 1 Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesHeadset, ProtocolHint: 0x18),
            new(VidSteelSeries, 0x12C2, "SteelSeries", "SteelSeries Arctis 9 Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesHeadset, ProtocolHint: 0x18),
            new(VidSteelSeries, 0x2202, "SteelSeries", "SteelSeries Arctis Nova 7", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesHeadset, ProtocolHint: 0xB0),
            new(VidSteelSeries, 0x220E, "SteelSeries", "SteelSeries Arctis Nova Pro Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SteelSeriesHeadset, ProtocolHint: 0xB0),

            // 6. HyperX Wireless Mice & Headsets
            new(VidHpHyperX, 0x0A99, "HyperX", "HyperX Pulsefire Haste 2 Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.HyperXHaste2),
            new(VidHpHyperX, 0x0696, "HyperX", "HyperX Pulsefire Haste Wireless", BluetoothDeviceCategory.Mouse, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.HyperXHaste2),
            new(VidHpHyperX, 0x098D, "HyperX", "HyperX Cloud Alpha Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.HyperXAlpha),
            new(VidHpHyperX, 0x018B, "HyperX", "HyperX Cloud II Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.HyperXAlpha),
            new(VidKingstonHyperX, 0x1718, "HyperX", "HyperX Cloud II Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.HyperXAlpha),
            new(VidKingstonHyperX, 0x16C4, "HyperX", "HyperX Cloud Flight", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.HyperXAlpha),
            new(VidHpHyperX, 0x05B7, "HyperX", "HyperX Cloud III Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.HyperXCloud3),
            new(VidHpHyperX, 0x0B99, "HyperX", "HyperX Cloud III S Wireless", BluetoothDeviceCategory.Headphones, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.HyperXCloud3),

            // 7. Xbox Wireless Adapter & Sony DualShock 4 / DualSense
            new(VidMicrosoft, 0x02E6, "Microsoft", "Xbox Wireless Adapter", BluetoothDeviceCategory.Gamepad, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.XboxXInput, SupportsMultiSlot: true),
            new(VidMicrosoft, 0x02FE, "Microsoft", "Xbox Wireless Adapter", BluetoothDeviceCategory.Gamepad, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.XboxXInput, SupportsMultiSlot: true),
            new(VidSony, 0x0BA0, "Sony", "DUALSHOCK 4 Wireless Adaptor", BluetoothDeviceCategory.Gamepad, BluetoothTransportKind.UsbWireless24G, UsbWirelessProtocolKind.SonyDualShock4),
            new(VidSony, 0x05C4, "Sony", "DualShock 4 Controller", BluetoothDeviceCategory.Gamepad, BluetoothTransportKind.UsbWirelessReceiver, UsbWirelessProtocolKind.SonyDualShock4),
            new(VidSony, 0x09CC, "Sony", "DualShock 4 Controller", BluetoothDeviceCategory.Gamepad, BluetoothTransportKind.UsbWirelessReceiver, UsbWirelessProtocolKind.SonyDualShock4),
            new(VidSony, 0x0CE6, "Sony", "DualSense Wireless Controller", BluetoothDeviceCategory.Gamepad, BluetoothTransportKind.UsbWirelessReceiver, UsbWirelessProtocolKind.SonyDualSense),
            new(VidSony, 0x0DF2, "Sony", "DualSense Edge Controller", BluetoothDeviceCategory.Gamepad, BluetoothTransportKind.UsbWirelessReceiver, UsbWirelessProtocolKind.SonyDualSense)
        };

        var dict = new Dictionary<(ushort, ushort), KnownUsbWirelessProfile>(items.Length);
        foreach (var p in items)
            dict[(p.VendorId, p.ProductId)] = p;
        return dict;
    }

    public static bool TryGetExactProfile(ushort vid, ushort pid, out KnownUsbWirelessProfile profile) =>
        ExactCatalog.TryGetValue((vid, pid), out profile!);

    /// <summary>
    /// Resolves a verified L2 protocol for an identified wireless USB receiver.
    /// Strictly allowlisted: never returns an active-write protocol for unknown VIDs.
    /// </summary>
    public static UsbWirelessProtocolKind ResolveProtocol(
        ushort vid,
        ushort pid,
        string name,
        BluetoothDeviceCategory category,
        bool has17ByteCompxEndpoint,
        bool has64ByteVendorEndpoint,
        out byte protocolHint)
    {
        protocolHint = 0;

        if (ExactCatalog.TryGetValue((vid, pid), out var exact))
        {
            protocolHint = exact.ProtocolHint;
            return exact.Protocol;
        }

        string lower = (name ?? "").ToLowerInvariant();
        bool nameSaysWireless = HasWirelessReceiverKeyword(lower);

        if (vid == VidLogitech && nameSaysWireless)
            return UsbWirelessProtocolKind.LogitechHidpp20;

        if (vid == VidRazer && nameSaysWireless)
        {
            protocolHint = category switch
            {
                BluetoothDeviceCategory.Keyboard => (byte)0x9F,
                BluetoothDeviceCategory.Headphones or BluetoothDeviceCategory.Earbuds => (byte)0x3F,
                _ => (byte)0x1F
            };
            return UsbWirelessProtocolKind.RazerPower90;
        }

        if (vid == VidAsus && nameSaysWireless && has64ByteVendorEndpoint)
            return UsbWirelessProtocolKind.AsusRog64;

        if (vid == VidCorsair && nameSaysWireless && has64ByteVendorEndpoint)
            return UsbWirelessProtocolKind.CorsairBragi64;

        if (vid == VidSteelSeries && nameSaysWireless)
        {
            if (category is BluetoothDeviceCategory.Headphones or BluetoothDeviceCategory.Earbuds)
            {
                protocolHint = lower.Contains("nova") ? (byte)0xB0 : (byte)0x18;
                return UsbWirelessProtocolKind.SteelSeriesHeadset;
            }
            protocolHint = (byte)0xD2;
            return UsbWirelessProtocolKind.SteelSeriesMouseKb;
        }

        if ((vid == VidHpHyperX || vid == VidKingstonHyperX) && nameSaysWireless)
        {
            if (category == BluetoothDeviceCategory.Mouse && has64ByteVendorEndpoint)
                return UsbWirelessProtocolKind.HyperXHaste2;
            if (lower.Contains("cloud iii"))
                return UsbWirelessProtocolKind.HyperXCloud3;
            if (lower.Contains("cloud"))
                return UsbWirelessProtocolKind.HyperXAlpha;
        }

        if (vid == VidRapoo)
            return UsbWirelessProtocolKind.RapooPassive07;

        if ((vid == VidGlorious || vid == VidPixArtGlorious) && lower.Contains("glorious") && nameSaysWireless)
            return UsbWirelessProtocolKind.GloriousPassive06;

        if (vid == VidBenqZowie && (nameSaysWireless || lower.Contains("dw") || lower.Contains("cw") || lower.Contains("zowie")))
            return UsbWirelessProtocolKind.ZowieDwCw;

        if (vid == VidEndgameGear && (nameSaysWireless || lower.Contains("xm2") || lower.Contains("op1")))
            return UsbWirelessProtocolKind.EndgameGear;

        // Compx / CX52850 / Nordic 17-byte OEM wireless mouse protocol:
        // Requires BOTH known Compx/Nordic mouse VID AND exact 17-byte HID endpoint length!
        if (has17ByteCompxEndpoint && vid is VidCompx or VidPulsar or VidPulsarLegacy or VidLamzu or VidAtkVgn or VidDarmoshark or VidMchose)
            return UsbWirelessProtocolKind.Compx17Byte;

        if (vid == VidMchose && category == BluetoothDeviceCategory.Keyboard && has64ByteVendorEndpoint)
            return UsbWirelessProtocolKind.MchoseKeyboard83;

        if (vid == VidKeychron && nameSaysWireless && has64ByteVendorEndpoint)
            return UsbWirelessProtocolKind.KeychronQmkA4;

        if (vid is VidAkkoMonsGeek or VidNuPhy && nameSaysWireless && has64ByteVendorEndpoint)
            return UsbWirelessProtocolKind.GenericKeyboardFeature64;

        return UsbWirelessProtocolKind.NoneL1Only;
    }

    public static string GetProtocolFamilyDisplayName(UsbWirelessProtocolKind kind) => kind switch
    {
        UsbWirelessProtocolKind.LogitechHidpp20 => "Logitech HID++ 2.0",
        UsbWirelessProtocolKind.RazerPower90 => "Razer Power HID",
        UsbWirelessProtocolKind.Compx17Byte => "Compx/Nordic 17B",
        UsbWirelessProtocolKind.AsusRog64 => "ASUS ROG HID",
        UsbWirelessProtocolKind.CorsairBragi64 => "Corsair Bragi",
        UsbWirelessProtocolKind.CorsairVoid => "Corsair VOID HID",
        UsbWirelessProtocolKind.SteelSeriesMouseKb => "SteelSeries HID",
        UsbWirelessProtocolKind.SteelSeriesHeadset => "SteelSeries Arctis/Nova",
        UsbWirelessProtocolKind.HyperXHaste2 => "HyperX Mouse HID",
        UsbWirelessProtocolKind.HyperXAlpha => "HyperX Cloud HID",
        UsbWirelessProtocolKind.HyperXCloud3 => "HyperX Cloud III HID",
        UsbWirelessProtocolKind.RapooPassive07 => "Rapoo 被动心跳",
        UsbWirelessProtocolKind.GloriousPassive06 => "Glorious 被动广播",
        UsbWirelessProtocolKind.ZowieDwCw => "Zowie HID",
        UsbWirelessProtocolKind.EndgameGear => "Endgame Gear HID",
        UsbWirelessProtocolKind.MchoseKeyboard83 => "MCHOSE Keyboard HID",
        UsbWirelessProtocolKind.KeychronQmkA4 => "Keychron QMK HID",
        UsbWirelessProtocolKind.GenericKeyboardFeature64 => "三模机械键盘 HID",
        UsbWirelessProtocolKind.XboxXInput => "Xbox XInput",
        UsbWirelessProtocolKind.SonyDualShock4 => "DualShock 4 HID",
        UsbWirelessProtocolKind.SonyDualSense => "DualSense HID",
        _ => "L1 通用 USB 枚举"
    };

    /// <summary>
    /// Honest radio-band labeling (ADR-0011):
    /// Only displays 2.4G / 5.8G / 星闪 / Bolt when backed by known VID/PID catalog or explicit device name;
    /// falls back to generic UsbWirelessReceiver otherwise (never blindly assumes 2.4G).
    /// </summary>
    public static BluetoothTransportKind ClassifyUsbWirelessBand(ushort vid, ushort pid, string name, string? busDesc = null)
    {
        if (ExactCatalog.TryGetValue((vid, pid), out var exact))
            return exact.TransportKind;

        string text = $"{name} {busDesc}".ToLowerInvariant();
        if (text.Contains("nearlink") || text.Contains("星闪"))
            return BluetoothTransportKind.UsbWirelessNearLink;
        if (text.Contains("bolt"))
            return BluetoothTransportKind.UsbWirelessBolt;
        if (text.Contains("5.8g") || text.Contains("5.8ghz") || text.Contains("5g wireless") || text.Contains("rapoo 5g") || text.Contains("5g 无线") || text.Contains("5g接收器"))
            return BluetoothTransportKind.UsbWireless58G;
        if (text.Contains("2.4g") || text.Contains("2.4ghz") || text.Contains("lightspeed") ||
            text.Contains("hyperspeed") || text.Contains("hyperpolling") || text.Contains("slipstream") ||
            text.Contains("unifying") || text.Contains("omni receiver") || text.Contains("2.4g 无线"))
            return BluetoothTransportKind.UsbWireless24G;

        return BluetoothTransportKind.UsbWirelessReceiver;
    }

    public static bool HasWirelessReceiverKeyword(string lowerText)
    {
        if (string.IsNullOrWhiteSpace(lowerText)) return false;
        string[] needles =
        {
            "receiver", "dongle", "wireless", "2.4g", "2.4ghz", "5.8g", "5.8ghz", "5g wireless", "rapoo 5g",
            "lightspeed", "unifying", "logi bolt", "bolt receiver", "hyperspeed", "hyperpolling",
            "slipstream", "omni receiver", "nearlink", "星闪", "无线", "接收器", "适配器", "nano receiver"
        };
        foreach (var n in needles)
            if (lowerText.Contains(n, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    public static bool IsExcludedBuiltInOrVirtualDevice(string? instanceId, string? name, string? manufacturer)
    {
        string id = (instanceId ?? "").Trim();
        string n = (name ?? "").Trim();
        string m = (manufacturer ?? "").Trim();

        if (id.StartsWith(@"ACPI\", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"VHF\", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"LGHUBDEVICE\", StringComparison.OrdinalIgnoreCase) ||
            id.Contains(@"VID_046D&PID_C231", StringComparison.OrdinalIgnoreCase) || // Logitech G HUB virtual mouse
            id.Contains(@"VID_046D&PID_C232", StringComparison.OrdinalIgnoreCase) || // Logitech G HUB virtual keyboard
            id.StartsWith(@"HID\HID_DEVICE_SYSTEM_VHF", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"HID\MSFT", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"HID\SYN", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"HID\ELAN", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"HID\PNP", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"HID\ITE", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"HID\UNIW", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith(@"HID\VID_048D", StringComparison.OrdinalIgnoreCase) || // ITE built-in laptop RGB/EC HID (Uniwill/Mechrevo)
            id.StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase))
            return true;

        if (n.Contains("Virtual HID", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("G HUB Virtual", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("Synthetic Gamepad", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("Touchpad", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("触控板", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("PS/2", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("I2C HID", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("Bluetooth Adapter", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("Root Hub", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("AURA LED Controller", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("LED Controller", StringComparison.OrdinalIgnoreCase) ||
            n.Contains("RGB Controller", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("Netease", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    public static bool IsAutoDetectedWirelessReceiver(
        ushort vid,
        ushort pid,
        string name,
        string? busDesc,
        bool hasStandardHidBattery,
        bool has17ByteCompxEndpoint)
    {
        if (ExactCatalog.ContainsKey((vid, pid)))
            return true;

        string combined = $"{name} {busDesc}".ToLowerInvariant();
        if (HasWirelessReceiverKeyword(combined))
            return true;

        if (hasStandardHidBattery)
            return true;

        if (vid == VidRapoo)
            return true;

        if (has17ByteCompxEndpoint && vid is VidCompx or VidPulsar or VidPulsarLegacy or VidLamzu or VidAtkVgn or VidDarmoshark or VidMchose)
            return true;

        return false;
    }

    /// <summary>
    /// Selects a process-isolated HID++ 2.0 software ID (4-bit non-zero, 0x08..0x0E) so
    /// Mechrevo.Console and Mechrevo.TrayOsd never collide on Windows HID broadcast handles
    /// and stay outside common Logitech G HUB software IDs (0x01..0x07).
    /// </summary>
    public static byte SelectLogitechSoftwareId(int processId, string? processName = null)
    {
        int parity = Math.Abs(processId) & 1;
        string name = processName ?? "";
        if (name.Contains("TrayOsd", StringComparison.OrdinalIgnoreCase))
            return parity == 0 ? (byte)0x0B : (byte)0x0D;
        if (name.Contains("Console", StringComparison.OrdinalIgnoreCase))
            return parity == 0 ? (byte)0x0A : (byte)0x0C;
        return (byte)(0x08 + (Math.Abs(processId) % 7));
    }

    /// <summary>
    /// Infers the real third-party brand when a 2.4G receiver spoofs Microsoft's Xbox 360
    /// VID/PID (045E:028E) while exposing its true brand in BusReportedDeviceDesc or Serial/InstanceId.
    /// </summary>
    public static string? InferThirdPartyBrandFromMetadata(string? combinedMetadata)
    {
        if (string.IsNullOrWhiteSpace(combinedMetadata))
            return null;

        string text = combinedMetadata;
        if (text.Contains("flydigi", StringComparison.OrdinalIgnoreCase) || text.Contains("飞智", StringComparison.OrdinalIgnoreCase))
            return "Flydigi";
        if (text.Contains("8bitdo", StringComparison.OrdinalIgnoreCase) || text.Contains("八位堂", StringComparison.OrdinalIgnoreCase))
            return "8BitDo";
        if (text.Contains("gamesir", StringComparison.OrdinalIgnoreCase) || text.Contains("盖世小鸡", StringComparison.OrdinalIgnoreCase))
            return "GameSir";
        if (text.Contains("gulikit", StringComparison.OrdinalIgnoreCase) || text.Contains("谷粒", StringComparison.OrdinalIgnoreCase))
            return "GuliKit";
        if (text.Contains("beitong", StringComparison.OrdinalIgnoreCase) || text.Contains("北通", StringComparison.OrdinalIgnoreCase))
            return "BeiTong";
        if (text.Contains("bigbig", StringComparison.OrdinalIgnoreCase) || text.Contains("墨将", StringComparison.OrdinalIgnoreCase))
            return "BIGBIG WON";
        if (text.Contains("machenike", StringComparison.OrdinalIgnoreCase) || text.Contains("机械师", StringComparison.OrdinalIgnoreCase))
            return "Machenike";
        if (text.Contains("easysmx", StringComparison.OrdinalIgnoreCase))
            return "EasySMX";
        if (text.Contains("thunderobot", StringComparison.OrdinalIgnoreCase) || text.Contains("雷神", StringComparison.OrdinalIgnoreCase))
            return "ThundeRobot";

        return null;
    }

    // ==================== 1. Logitech HID++ 2.0 ====================

    public static byte[] BuildHidpp20LongRequest(byte deviceIndex, byte featureIndex, byte functionId, byte swId, params byte[] args)
    {
        var buf = new byte[20];
        buf[0] = 0x11; // Long report
        buf[1] = deviceIndex;
        buf[2] = featureIndex;
        buf[3] = (byte)(((functionId & 0x0F) << 4) | (swId & 0x0F));
        int copyLen = Math.Min(args.Length, 16);
        if (copyLen > 0)
            Array.Copy(args, 0, buf, 4, copyLen);
        return buf;
    }

    public static byte[] BuildHidpp20ShortRequest(byte deviceIndex, byte featureIndex, byte functionId, byte swId, params byte[] args)
    {
        var buf = new byte[7];
        buf[0] = 0x10; // Short report
        buf[1] = deviceIndex;
        buf[2] = featureIndex;
        buf[3] = (byte)(((functionId & 0x0F) << 4) | (swId & 0x0F));
        int copyLen = Math.Min(args.Length, 3);
        if (copyLen > 0)
            Array.Copy(args, 0, buf, 4, copyLen);
        return buf;
    }

    /// <summary>Parses Logitech HID++ 2.0 Feature 0x1004 (UnifiedBattery) Function 0x01 GetStatus response.</summary>
    public static DecodedBatteryTelemetry? ParseLogitechUnifiedBattery0x1004(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 7) return null;
        if (resp[0] != 0x10 && resp[0] != 0x11) return null;

        int pct = resp[4];
        byte coarseLevel = resp[5];
        byte status = resp[6];

        // Strict HID++ 2.0 UnifiedBattery schema guards:
        // - coarseLevel only defines low 4 bits (0x01 critical .. 0x08 full); upper nibble MUST be 0.
        // - chargingStatus only defines 0=discharging, 1=recharging, 2=almost_full, 3=charged, 4=slow_recharge
        //   (5=invalid_battery, 6=thermal_error, >6 impossible such as ASCII firmware prefix bytes from 0x0003!).
        // - externalPowerStatus at resp[7] (long reports) is 0 or 1.
        if ((coarseLevel & 0xF0) != 0) return null;
        if (status > 4) return null;
        if (resp.Length >= 8 && resp[7] > 1) return null;
        if (pct == 0 && coarseLevel == 0) return null;

        if (pct == 0 && coarseLevel != 0)
        {
            // Fallback coarse bits (bit0=critical 5%, bit1=low 20%, bit2=good 50%, bit3=full 90%)
            if ((coarseLevel & 0x08) != 0) pct = 90;
            else if ((coarseLevel & 0x04) != 0) pct = 50;
            else if ((coarseLevel & 0x02) != 0) pct = 20;
            else if ((coarseLevel & 0x01) != 0) pct = 5;
        }
        if (pct < 0 || pct > 100) return null;

        bool charging = status is 1 or 2 or 4;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "HID++ 2.0 UnifiedBattery");
    }

    /// <summary>Parses Logitech HID++ 2.0 Feature 0x1000 (BatteryStatus) Function 0x00 response.</summary>
    public static DecodedBatteryTelemetry? ParseLogitechBatteryStatus0x1000(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 7) return null;
        if (resp[0] != 0x10 && resp[0] != 0x11) return null;
        int pct = resp[4];
        byte nextLevel = resp[5];
        byte status = resp[6];
        if (pct < 0 || pct > 100 || nextLevel > 100 || status > 4) return null;
        bool charging = status is 1 or 2 or 4;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "HID++ 2.0 BatteryStatus");
    }

    /// <summary>Parses Logitech HID++ 2.0 Feature 0x1001 (BatteryVoltage) Function 0x00 response.</summary>
    public static DecodedBatteryTelemetry? ParseLogitechBatteryVoltage0x1001(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 7) return null;
        if (resp[0] != 0x10 && resp[0] != 0x11) return null;
        int mv = (resp[4] << 8) | resp[5];
        if (mv < 2500 || mv > 5000) return null;
        byte flags = resp[6];
        // Reserved bits 3..6 must be zero in HID++ 2.0 BatteryVoltage status byte
        if ((flags & 0x78) != 0) return null;
        bool charging = (flags & 0x80) != 0 && (flags & 0x07) is 0 or 1 or 2;
        int pct = EstimateLiIonPercentFromMillivolts(mv);
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, VoltageMv: mv, SourceTag: "HID++ 2.0 BatteryVoltage");
    }

    public static BluetoothDeviceCategory MapLogitechDeviceType(byte hidppDeviceType) => hidppDeviceType switch
    {
        0 or 2 => BluetoothDeviceCategory.Keyboard,
        3 or 4 or 5 => BluetoothDeviceCategory.Mouse,
        8 => BluetoothDeviceCategory.Headphones,
        _ => BluetoothDeviceCategory.Generic
    };

    /// <summary>Maps Logitech HID++ 1.0 receiver pairing info (reg 0xB5 sub 0x20+slot, byte 11) device type.</summary>
    public static BluetoothDeviceCategory MapLogitechPairingDeviceType(byte pairingDeviceType) => pairingDeviceType switch
    {
        0x01 or 0x03 => BluetoothDeviceCategory.Keyboard,
        0x02 or 0x08 or 0x09 => BluetoothDeviceCategory.Mouse,
        0x07 => BluetoothDeviceCategory.Headphones,
        _ => BluetoothDeviceCategory.Generic
    };

    /// <summary>Parses Logitech HID++ 1.0 receiver pairing name response (11 FF 83 B5 4x [len] [utf8...]).</summary>
    public static string? ParseLogitechPairingName0xB5(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 7 || resp[0] != 0x11 || resp[2] != 0x83 || resp[3] != 0xB5)
            return null;
        if ((resp[4] & 0xF0) != 0x40) return null;
        int len = Math.Clamp((int)resp[5], 0, Math.Min(14, resp.Length - 6));
        if (len <= 0) return null;
        string s = Encoding.UTF8.GetString(resp.Slice(6, len)).TrimEnd('\0').Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    public static int EstimateLiIonPercentFromMillivolts(int mv)
    {
        // Standard 1S Li-ion discharge LUT (Logitech / Zowie / Compx)
        (int Mv, int Pct)[] lut =
        {
            (4186, 100), (4156, 95), (4120, 90), (4080, 85), (4035, 80),
            (3990, 75), (3950, 70), (3910, 65), (3875, 60), (3845, 55),
            (3818, 50), (3795, 45), (3775, 40), (3755, 35), (3735, 30),
            (3715, 25), (3690, 20), (3660, 15), (3620, 10), (3550, 5), (3400, 1)
        };
        if (mv >= lut[0].Mv) return 100;
        if (mv <= lut[^1].Mv) return 1;
        for (int i = 0; i < lut.Length - 1; i++)
        {
            if (mv <= lut[i].Mv && mv >= lut[i + 1].Mv)
            {
                double t = (double)(mv - lut[i + 1].Mv) / Math.Max(1, lut[i].Mv - lut[i + 1].Mv);
                return Math.Clamp((int)Math.Round(lut[i + 1].Pct + t * (lut[i].Pct - lut[i + 1].Pct)), 1, 100);
            }
        }
        return 50;
    }

    // ==================== 2. Razer 90-Byte Power Class (0x07) ====================

    public static byte[] BuildRazerPowerFeatureReport(byte transactionId, byte commandId, bool includeReportIdZero = true)
    {
        var raw = new byte[90];
        raw[0] = 0x00;          // Status: new command
        raw[1] = transactionId; // 0x1F mouse, 0x9F keyboard, 0x3F headset, 0xFF legacy
        raw[5] = 0x02;          // Data size
        raw[6] = 0x07;          // Command class: Power
        raw[7] = commandId;     // 0x80 get battery, 0x84 get charging
        raw[88] = ComputeRazerChecksum(raw);

        if (!includeReportIdZero) return raw;
        var withId = new byte[91];
        withId[0] = 0x00;
        Array.Copy(raw, 0, withId, 1, 90);
        return withId;
    }

    public static byte ComputeRazerChecksum(ReadOnlySpan<byte> frame90)
    {
        byte crc = 0;
        int end = Math.Min(frame90.Length, 88);
        for (int i = 2; i < end; i++)
            crc ^= frame90[i];
        return crc;
    }

    public static (int? BatteryPercent, bool? IsOnline) ParseRazerBatteryResponse(ReadOnlySpan<byte> frame)
    {
        // Accept either 90-byte raw frame or 91-byte frame prefixed with ReportId 0x00
        var f = frame.Length >= 91 && frame[0] == 0x00 && frame[7] == 0x07 ? frame.Slice(1, 90) : frame;
        if (f.Length < 90) return (null, null);
        if (f[6] != 0x07 || f[7] != 0x80) return (null, null);
        if (ComputeRazerChecksum(f) != f[88]) return (null, null);

        if (f[0] == 0x04) // Timeout / sleeping wireless peripheral
            return (null, false);
        if (f[0] != 0x02) // Not success
            return (null, null);

        byte rawLevel = f[9];
        if (rawLevel == 0 && f[8] == 0)
            return (null, false);
        int pct = Math.Clamp((int)Math.Round(rawLevel * 100.0 / 255.0), 0, 100);
        return (pct, true);
    }

    public static bool? ParseRazerChargingResponse(ReadOnlySpan<byte> frame)
    {
        var f = frame.Length >= 91 && frame[0] == 0x00 && frame[7] == 0x07 ? frame.Slice(1, 90) : frame;
        if (f.Length < 90) return null;
        if (f[0] != 0x02 || f[6] != 0x07 || f[7] != 0x84) return null;
        if (ComputeRazerChecksum(f) != f[88]) return null;
        return f[9] != 0 || f[11] != 0;
    }

    // ==================== 3. Compx / CX52850 / Nordic 17-Byte (0x08 0x04) ====================

    public static byte[] BuildCompxBatteryQuery()
    {
        var buf = new byte[17];
        buf[0] = 0x08;
        buf[1] = 0x04;
        buf[16] = ComputeCompxChecksum(buf);
        return buf;
    }

    public static byte ComputeCompxChecksum(ReadOnlySpan<byte> frame17)
    {
        int sum = 0;
        for (int i = 0; i < 16 && i < frame17.Length; i++)
            sum += frame17[i];
        return (byte)((0x55 - (sum & 0xFF)) & 0xFF);
    }

    public static bool VerifyCompxChecksum(ReadOnlySpan<byte> frame17)
    {
        if (frame17.Length < 17) return false;
        int sum = 0;
        for (int i = 0; i < 17; i++) sum += frame17[i];
        return (sum & 0xFF) == 0x55;
    }

    public static DecodedBatteryTelemetry? ParseCompxBatteryResponse(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 17) return null;
        if (resp[0] != 0x08 || resp[1] != 0x04) return null;
        if (!VerifyCompxChecksum(resp)) return null;

        int pct = resp[6];
        bool charging = resp[7] != 0;
        int mv = (resp[8] << 8) | resp[9];
        if (pct == 0 && mv == 0)
            return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "Compx 17B");
        if (pct > 100) return null;

        return new DecodedBatteryTelemetry(
            pct,
            charging,
            IsOnline: true,
            VoltageMv: mv is >= 2500 and <= 5000 ? mv : null,
            SourceTag: "Compx 17B");
    }

    // ==================== 4. ASUS ROG 64-Byte (0x12 0x07) ====================

    public static byte[] BuildAsusRogBatteryQuery(byte reportId = 0x00)
    {
        var buf = new byte[65];
        buf[0] = reportId;
        buf[1] = 0x12;
        buf[2] = 0x07;
        return buf;
    }

    public static DecodedBatteryTelemetry? ParseAsusRogBatteryResponse(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 11) return null;
        int offset = (resp[0] == 0x12 && resp[1] == 0x07) ? -1 : 0;
        if (resp[1 + offset] != 0x12 || resp[2 + offset] != 0x07) return null;
        int pct = resp[5 + offset];
        if (pct < 0 || pct > 100) return null;
        bool charging = resp[10 + offset] > 0;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "ASUS ROG HID");
    }

    // ==================== 5. Corsair Bragi (0x02 0x0F / 0x10) & VOID (0xC9 0x64) ====================

    public static byte[] BuildCorsairBragiGetProperty(byte childId, byte propertyId, int reportLength = 65)
    {
        var buf = new byte[Math.Max(65, reportLength)];
        buf[0] = 0x00;
        buf[1] = childId; // 0x08 direct, 0x09..0x0F Slipstream child
        buf[2] = 0x02;    // GET_PROPERTY
        buf[3] = propertyId;
        return buf;
    }

    public static DecodedBatteryTelemetry? ParseCorsairBragiBatteryResponse(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 7) return null;
        // Response: [ReportId?], [ChildId], [Cmd=0x02], [Err=0x00], [ValLo], [ValHi]
        int off = resp[0] == 0x00 ? 1 : 0;
        if (resp.Length < off + 6) return null;
        if (resp[off + 1] != 0x02) return null;
        if (resp[off + 2] != 0x00) // Non-zero Bragi error -> offline or unsupported
            return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "Corsair Bragi");

        ushort tenths = (ushort)(resp[off + 3] | (resp[off + 4] << 8));
        if (tenths > 1000) return null;
        int pct = Math.Clamp((int)Math.Round(tenths / 10.0), 0, 100);
        return new DecodedBatteryTelemetry(pct, false, IsOnline: true, SourceTag: "Corsair Bragi");
    }

    public static bool? ParseCorsairBragiChargingResponse(ReadOnlySpan<byte> resp)
    {
        int off = resp.Length > 0 && resp[0] == 0x00 ? 1 : 0;
        if (resp.Length < off + 4) return null;
        if (resp[off + 1] != 0x02 || resp[off + 2] != 0x00) return null;
        // Corsair Bragi battery status: 2 = charging, 1 = discharging, 3 = full
        return resp[off + 3] == 2;
    }

    public static DecodedBatteryTelemetry? ParseCorsairVoidBatteryResponse(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 5) return null;
        if (resp[0] != 0x64 && resp[1] != 0x64) return null;
        int off = resp[0] == 0x64 ? 0 : 1;
        if (resp.Length < off + 5) return null;
        byte state = resp[off + 4];
        if (state == 0) return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "Corsair VOID");
        bool charging = (resp[off + 2] & 0x80) != 0 || state is 4 or 5;
        int pct = resp[off + 2] & 0x7F;
        if (pct > 100) return null;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "Corsair VOID");
    }

    // ==================== 6. SteelSeries Mice/Keyboards (0x92 / 0xD2) & Headsets ====================

    public static DecodedBatteryTelemetry? ParseSteelSeriesMouseKbBattery(ReadOnlySpan<byte> resp, byte expectedCmd)
    {
        if (resp.Length < 2) return null;
        int off = resp[0] == expectedCmd ? 0 : (resp.Length >= 3 && resp[1] == expectedCmd ? 1 : -1);
        if (off < 0) return null;
        byte val = resp[off + 1];
        if (val == 0) return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "SteelSeries HID");
        bool charging = (val & 0x80) != 0;
        int rawStep = val & 0x7F;
        if (rawStep < 1 || rawStep > 21) return null;
        int pct = Math.Clamp((rawStep - 1) * 5, 0, 100);
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "SteelSeries HID");
    }

    public static DecodedBatteryTelemetry? ParseSteelSeriesHeadsetBattery(ReadOnlySpan<byte> resp, byte subCmd)
    {
        if (resp.Length < 4) return null;
        int off = resp[0] == 0x06 ? 0 : (resp[1] == 0x06 ? 1 : -1);
        if (off < 0 || resp.Length < off + 4) return null;
        if (resp[off + 1] != subCmd) return null;
        int raw = resp[off + 2];
        if (raw == 0) return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "SteelSeries Headset");
        int pct = raw <= 100 ? raw : Math.Clamp((raw - 1) * 25, 0, 100);
        bool charging = resp.Length > off + 3 && resp[off + 3] == 1;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "SteelSeries Headset");
    }

    // ==================== 7. HyperX Haste 2 / Cloud Alpha / Cloud III ====================

    public static DecodedBatteryTelemetry? ParseHyperXHaste2Battery(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 9) return null;
        if (resp[0] != 0x51 || resp[1] != 0x02) return null;
        bool online = resp[8] != 0;
        if (!online) return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "HyperX Mouse HID");
        int pct = resp[2];
        if (pct > 100) return null;
        bool charging = resp[3] != 0;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "HyperX Mouse HID");
    }

    public static DecodedBatteryTelemetry? ParseHyperXAlphaBattery(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 4) return null;
        if (resp[0] != 0x21 || resp[1] != 0xBB || resp[2] != 0x0B) return null;
        int pct = resp[3];
        if (pct == 0) return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "HyperX Cloud HID");
        if (pct > 100) return null;
        return new DecodedBatteryTelemetry(pct, false, IsOnline: true, SourceTag: "HyperX Cloud HID");
    }

    public static DecodedBatteryTelemetry? ParseHyperXCloud3Battery(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 8) return null;
        // Polled response: 0C 02 03 01 00 06 <pct> <mvHi> <mvLo>
        if (resp[0] == 0x0C && resp[1] == 0x02 && resp[2] == 0x03 && resp[5] == 0x06)
        {
            int pct = resp[6];
            if (pct == 0) return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "HyperX Cloud III");
            if (pct > 100) return null;
            int? mv = resp.Length >= 9 ? (resp[7] << 8) | resp[8] : null;
            return new DecodedBatteryTelemetry(pct, false, IsOnline: true, VoltageMv: mv is >= 2500 and <= 5000 ? mv : null, SourceTag: "HyperX Cloud III");
        }
        // Unsolicited event: 0D 02 03 00 01 <pct>
        if (resp[0] == 0x0D && resp[1] == 0x02 && resp[2] == 0x03 && resp[4] == 0x01 && resp[5] <= 100)
            return new DecodedBatteryTelemetry(resp[5], false, IsOnline: true, SourceTag: "HyperX Cloud III");
        return null;
    }

    // ==================== 8. Rapoo 2.4G / 5G Passive Heartbeat (0x07, 19B) ====================

    public static DecodedBatteryTelemetry? ParseRapooPassiveHeartbeat0x07(ReadOnlySpan<byte> report)
    {
        if (report.Length < 19) return null;
        if (report[0] != 0x07) return null;

        int dpiX = report[3] | (report[4] << 8);
        int dpiY = report[5] | (report[6] << 8);
        if ((dpiX != 0 && (dpiX < 50 || dpiX > 45000)) || (dpiY != 0 && (dpiY < 50 || dpiY > 45000)))
            return null;

        int pct = report[8];
        if (pct > 100) return null;

        bool linked = (report[18] & 0x80) != 0;
        int rawRssi = report[18] & 0x7F;
        int? rssiDbm = rawRssi > 0 ? -rawRssi : null;
        bool charging = report[7] == 0 || report[7] == 2; // 1 = discharging/on-battery

        if (!linked)
            return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "Rapoo 被动心跳");

        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SignalDbm: rssiDbm, SourceTag: "Rapoo 被动心跳");
    }

    // ==================== 9. Glorious Passive Report (0x06 0xFB) ====================

    public static DecodedBatteryTelemetry? ParseGloriousPassiveReport0x06(ReadOnlySpan<byte> report)
    {
        if (report.Length < 4) return null;
        if (report[0] != 0x06 || report[1] != 0xFB) return null;
        int pct = report[2];
        if (pct > 100) return null;
        bool charging = (report[3] & 0x01) != 0;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "Glorious 被动广播");
    }

    // ==================== 10. Zowie DW/CW & Endgame Gear ====================

    public static byte[] BuildZowieBatteryQuery()
    {
        var buf = new byte[65];
        buf[0] = 0x08;
        buf[1] = 0xB4;
        buf[2] = 0x15;
        return buf;
    }

    public static DecodedBatteryTelemetry? ParseZowieBatteryResponse(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 8) return null;
        if (resp[0] != 0x08 || resp[1] != 0xB4) return null;
        int pct = resp[4];
        if (pct <= 100 && pct > 0)
            return new DecodedBatteryTelemetry(pct, resp[5] != 0, IsOnline: true, SourceTag: "Zowie HID");
        int mv = (resp[4] << 8) | resp[5];
        if (mv is >= 3300 and <= 4350)
            return new DecodedBatteryTelemetry(EstimateLiIonPercentFromMillivolts(mv), false, IsOnline: true, VoltageMv: mv, SourceTag: "Zowie HID");
        return null;
    }

    public static DecodedBatteryTelemetry? ParseEndgameGearBatteryResponse(ReadOnlySpan<byte> resp)
    {
        if (resp.Length < 6) return null;
        if (resp[0] != 0xA1 && resp[0] != 0xB4 && resp[1] != 0xA1 && resp[1] != 0xB4) return null;
        int off = (resp[0] is 0xA1 or 0xB4) ? 0 : 1;
        int pct = resp[off + 2];
        if (pct == 0) return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "Endgame Gear HID");
        if (pct > 100) return null;
        bool charging = resp[off + 3] != 0;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "Endgame Gear HID");
    }

    // ==================== 11. Wireless Mechanical Keyboards (MCHOSE / Keychron QMK / Verified 64B) ====================

    public static byte[] BuildKeyboardFeatureQuery64(byte cmd, byte reportId = 0x00)
    {
        var buf = new byte[65];
        buf[0] = reportId;
        buf[1] = cmd;
        return buf;
    }

    public static DecodedBatteryTelemetry? ParseKeyboardFeatureBatteryResponse(ReadOnlySpan<byte> resp, byte expectedCmd, string sourceTag)
    {
        if (resp.Length < 6) return null;
        int off = resp[0] == expectedCmd ? 0 : (resp[1] == expectedCmd ? 1 : -1);
        if (off < 0) return null;
        // Strict validation: battery byte must sit within 1..100 and charging flag must be 0 or 1
        int pct = resp[off + 2];
        byte chg = resp[off + 3];
        if (pct < 1 || pct > 100 || chg > 2) return null;
        return new DecodedBatteryTelemetry(pct, chg == 1, IsOnline: true, SourceTag: sourceTag);
    }

    // ==================== 12. Gamepads: Xbox WGI / XInput & Sony DualShock 4 / DualSense ====================

    public static bool IsXboxWirelessAdapterPid(ushort pid) =>
        pid is 0x02E6 or 0x02FE or 0x02F9;

    public static bool IsXboxBluetoothOnlyPid(ushort pid) =>
        pid is 0x02E0 or 0x02FD or 0x0B05 or 0x0B13 or 0x0B20 or 0x0B21 or 0x0B22;

    public static bool IsXboxAdapterAuxiliaryPid(ushort pid) =>
        pid is 0x0B02;

    public static string ResolveXboxControllerModelName(ushort pid, string? fallbackDisplayName = null) => pid switch
    {
        0x0B00 or 0x0B05 or 0x0B22 => "Xbox Elite Wireless Controller Series 2",
        0x0B12 or 0x0B13 or 0x0B20 => "Xbox Wireless Controller (Series X|S)",
        0x02E3 => "Xbox Elite Wireless Controller",
        0x02EA or 0x02E0 or 0x02FD => "Xbox One S Wireless Controller",
        0x02D1 or 0x02DD => "Xbox One Wireless Controller",
        0x0B0A or 0x0B21 => "Xbox Adaptive Controller",
        _ => !string.IsNullOrWhiteSpace(fallbackDisplayName) &&
             !fallbackDisplayName.Equals("Xbox One Game Controller", StringComparison.OrdinalIgnoreCase) &&
             !fallbackDisplayName.Equals("Controller (Xbox One For Windows)", StringComparison.OrdinalIgnoreCase)
            ? fallbackDisplayName.Trim()
            : "Xbox 无线手柄"
    };

    public static DecodedBatteryTelemetry? MapWgiBatteryReport(
        Windows.System.Power.BatteryStatus status,
        int? remainingMwh,
        int? fullChargeMwh)
    {
        if (status == Windows.System.Power.BatteryStatus.NotPresent)
            return null;

        bool isCharging = status == Windows.System.Power.BatteryStatus.Charging;
        int? pct = null;
        if (fullChargeMwh is > 0 && remainingMwh is >= 0)
        {
            int rounded = (int)Math.Round(remainingMwh.Value * 100.0 / fullChargeMwh.Value, MidpointRounding.AwayFromZero);
            pct = Math.Clamp(rounded, 0, 100);
        }

        if (!pct.HasValue && !isCharging)
            return null;

        return new DecodedBatteryTelemetry(pct, isCharging, IsOnline: true, SourceTag: "Xbox WGI");
    }

    public static DecodedBatteryTelemetry? MapXInputBatteryInfo(byte batteryType, byte batteryLevel)
    {
        // XInput BATTERY_TYPE_DISCONNECTED = 0x00, BATTERY_TYPE_WIRED = 0x01, ALKALINE = 0x02, NIMH = 0x03
        if (batteryType == 0x00)
            return new DecodedBatteryTelemetry(null, false, IsOnline: false, SourceTag: "Xbox XInput");
        if (batteryType == 0x01)
            return new DecodedBatteryTelemetry(100, true, IsOnline: true, SourceTag: "Xbox XInput");

        int? pct = batteryLevel switch
        {
            0 => 5,   // BATTERY_LEVEL_EMPTY
            1 => 25,  // BATTERY_LEVEL_LOW
            2 => 65,  // BATTERY_LEVEL_MEDIUM
            3 => 100, // BATTERY_LEVEL_FULL
            _ => null
        };
        return pct.HasValue
            ? new DecodedBatteryTelemetry(pct.Value, false, IsOnline: true, SourceTag: "Xbox XInput")
            : null;
    }

    /// <summary>Parses Sony DualShock 4 USB Input Report 0x01 (byte 30 relative to payload = byte 31 with Report ID).</summary>
    public static DecodedBatteryTelemetry? ParseDualShock4UsbInputReport(ReadOnlySpan<byte> report)
    {
        if (report.Length < 32 || report[0] != 0x01) return null;
        byte b = report[31]; // ReportId (0) + payload offset 30
        bool cableConnected = (b & 0x10) != 0;
        int raw = b & 0x0F;
        int pct = cableConnected
            ? (raw >= 10 ? 100 : Math.Clamp(raw * 10, 0, 100))
            : Math.Clamp(raw * 10 + 5, 5, 100);
        bool charging = cableConnected && raw < 10;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "DualShock 4 HID");
    }

    /// <summary>Parses Sony DualSense USB Input Report 0x01 (payload byte 53 = byte 54 with Report ID).</summary>
    public static DecodedBatteryTelemetry? ParseDualSenseUsbInputReport(ReadOnlySpan<byte> report)
    {
        if (report.Length < 55 || report[0] != 0x01) return null;
        byte status0 = report[54]; // ReportId (0) + payload offset 53
        int level = status0 & 0x0F;          // 0..10
        int chargeStatus = (status0 >> 4) & 0x0F; // 0=discharging, 1=charging, 2=full
        if (level > 10) return null;
        int pct = chargeStatus == 2 ? 100 : Math.Clamp(level * 10 + 5, 5, 100);
        bool charging = chargeStatus == 1;
        return new DecodedBatteryTelemetry(pct, charging, IsOnline: true, SourceTag: "DualSense HID");
    }

    // ==================== L2 Safety Circuit Breaker ====================

    public sealed class ProtocolCircuitBreaker
    {
        private readonly int _failureThreshold;
        private readonly TimeSpan _cooldown;
        private readonly ConcurrentDictionary<string, (int Failures, DateTime? TrippedUntilUtc)> _state = new(StringComparer.OrdinalIgnoreCase);

        public ProtocolCircuitBreaker(int failureThreshold = 3, TimeSpan? cooldown = null)
        {
            _failureThreshold = Math.Max(1, failureThreshold);
            _cooldown = cooldown ?? TimeSpan.FromMinutes(5);
        }

        public bool IsTripped(string hardwareKey, DateTime? nowUtc = null)
        {
            if (!_state.TryGetValue(hardwareKey, out var entry) || !entry.TrippedUntilUtc.HasValue)
                return false;
            var now = nowUtc ?? DateTime.UtcNow;
            if (now >= entry.TrippedUntilUtc.Value)
            {
                _state.TryRemove(hardwareKey, out _);
                return false;
            }
            return true;
        }

        public void RecordSuccess(string hardwareKey)
        {
            _state.TryRemove(hardwareKey, out _);
        }

        public bool RecordFailure(string hardwareKey, DateTime? nowUtc = null)
        {
            var now = nowUtc ?? DateTime.UtcNow;
            var updated = _state.AddOrUpdate(
                hardwareKey,
                _ => (1, 1 >= _failureThreshold ? now.Add(_cooldown) : (DateTime?)null),
                (_, prev) =>
                {
                    int next = prev.Failures + 1;
                    return (next, next >= _failureThreshold ? now.Add(_cooldown) : prev.TrippedUntilUtc);
                });
            return updated.TrippedUntilUtc.HasValue;
        }
    }
}
