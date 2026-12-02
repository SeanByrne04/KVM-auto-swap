# KVM Auto Swap

Switch a cheap 2-port HDMI KVM between PCs by pressing **Pause/Break** on the keyboard, instead of reaching for the button.

![Thumbnail](docs/images/thumbnail.png)

**Video guide:** <YouTube link>

## How it works

1. A small tray app (`KvmBridge`) runs on **both** PCs and listens for the Pause/Break key.
2. It sends `S` over USB serial to an **ESP32** plugged into one of the KVM's USB ports. That port is always connected to whichever PC is active.
3. The ESP32 pulses GPIO4, which turns on a **PN2222A transistor** wired across the KVM's switch button. The KVM switches.

The KVM's own button keeps working as normal.

![Circuit](docs/images/01_circuit_schematic.png)

## Parts

| Part | Notes |
|---|---|
| 2-port HDMI KVM switch | Unbranded, board marked `HA-416` (any KVM with a simple push button should work) |
| ESP32 DevKit (ESP-WROOM-32, CP2102) | Classic Nano also works with the same firmware |
| PN2222A NPN transistor | 2N2222 / S8050 / BC547 also fine (check the pinout) |
| 1 kΩ resistor | 330 Ω – 4.7 kΩ works |
| Micro-USB cable | Only needed if mounting the ESP32 inside the KVM |

## Wiring

PN2222A, flat face towards you, legs down: **E (left) · B (middle) · C (right)**

| From | To |
|---|---|
| ESP32 **D4** | 1 kΩ resistor → transistor **B** |
| Transistor **C** | KVM button pad that measures **5 V** |
| Transistor **E** | KVM button pad that measures **0 V** |

No separate ground wire is needed: the ESP32 and KVM share ground through the USB connection.

![Physical wiring](docs/images/02_physical_wiring.png)

### Optional: ESP32 inside the KVM

Solder the wires of a micro-USB cable directly to the pins on the back of one of the KVM's USB-A ports, then plug the micro-USB end into the ESP32. That port is then reserved for the ESP32.

![USB port pinout](docs/images/03_usb_port_pinout.png)

> Boards differ. **Measure your own button pads and port pins with a multimeter** before soldering.

## Software

### Firmware (`firmware/`, PlatformIO)

1. Open the `firmware` folder in VS Code with PlatformIO.
2. Plug the ESP32 into your PC and click **Upload**. Hold **BOOT** if it sticks on `Connecting...`.
3. Test in the serial monitor (115200 baud): `S` → `OK SWITCH 1 ...`, `?` → `KVMBRIDGE v1 ...`

Windows needs the [CP210x driver](https://www.silabs.com/developer-tools/usb-to-uart-bridge-vcp-drivers) for the ESP32's USB chip.

### PC app (`KvmBridge.cs`)

1. Run `build.bat`. It uses the C# compiler built into Windows, so there's nothing to install. Or download `KvmBridge.exe` from [Releases](../../releases).
2. Run `KvmBridge.exe` on **both** PCs. The tray icon turns green when it finds the ESP32.
3. Right-click the tray icon → **Run at startup**.

The app auto-detects the ESP32's COM port, reconnects after each switch, and resets the ESP32 if it doesn't respond. Double-click the tray icon to see the log.

## Safety

This is a rough project guide, not a soldering tutorial. Unplug the KVM while soldering, use an iron stand and proper tools, and insulate any bare legs (the KVM case is metal). Follow at your own risk.

## Licence

MIT. See [LICENSE](LICENSE).
