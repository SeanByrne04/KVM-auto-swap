#include <Arduino.h>

// KVM Bridge - Arduino Nano firmware
// The Nano plugs into one of the KVM's USB ports, so it always appears on whichever PC is active.
// The PC app sends "S" over serial when you press Pause; the Nano "presses" the KVM button via an optocoupler.
//
// Serial: 115200 baud, newline-terminated commands
//   S     -> switch: replies "OK SWITCH <n> src=serial t=<ms>", then pulses the output
//   ?     -> identify: replies "KVMBRIDGE v1 count=<n> uptime=<ms>"
//   PING  -> replies "PONG"
//
// Wiring (pins below are for the Nano; on an ESP32 use GPIO4 out, GPIO13 button, onboard LED GPIO2):
//   D4  -> 330 ohm resistor -> PC817 pin 1 (anode)
//   GND -> PC817 pin 2 (cathode)
//   PC817 pin 4 (collector) -> KVM button pad that measures HIGHER voltage
//   PC817 pin 3 (emitter)   -> KVM button pad that measures 0 V / ground
//   Optional desk button: D3 -> button -> GND
//
// Test mode: with nothing wired, every switch blinks the onboard LED (pin 13 on a Nano, GPIO2 on an ESP32).

#if defined(ARDUINO_ARCH_ESP32)
// ESP32 DevKit: GPIO4 is safe to use; GPIO3 is the USB serial RX pin, so the button moves to GPIO13.
const uint8_t OUT_PIN = 4;            // drives the optocoupler LED
const uint8_t BTN_PIN = 13;           // optional physical button to GND
const uint8_t LED_PIN = 2;            // onboard blue LED on most ESP32 DevKit boards
#else
const uint8_t OUT_PIN = 4;            // drives the optocoupler LED
const uint8_t BTN_PIN = 3;            // optional physical button to GND
const uint8_t LED_PIN = LED_BUILTIN;  // pin 13 on a Nano
#endif
const unsigned long PULSE_MS = 150;   // how long to "hold" the KVM button
const unsigned long BTN_DEBOUNCE_MS = 40;

unsigned long switchCount = 0;
char cmd[16];
uint8_t cmdLen = 0;

bool btnLastStable = HIGH;
bool btnLastRead = HIGH;
unsigned long btnChangedAt = 0;

void doSwitch(const __FlashStringHelper *source) {
  switchCount++;
  // reply BEFORE pulsing: once the KVM switches, this USB link moves to the other PC
  Serial.print(F("OK SWITCH "));
  Serial.print(switchCount);
  Serial.print(F(" src="));
  Serial.print(source);
  Serial.print(F(" t="));
  Serial.println(millis());
  Serial.flush();

  digitalWrite(OUT_PIN, HIGH);
  digitalWrite(LED_PIN, HIGH);
  delay(PULSE_MS);
  digitalWrite(OUT_PIN, LOW);
  digitalWrite(LED_PIN, LOW);
}

void handleCommand(const char *c) {
  if (strcmp(c, "S") == 0 || strcmp(c, "s") == 0) {
    doSwitch(F("serial"));
  } else if (strcmp(c, "?") == 0) {
    Serial.print(F("KVMBRIDGE v1 count="));
    Serial.print(switchCount);
    Serial.print(F(" uptime="));
    Serial.println(millis());
  } else if (strcmp(c, "PING") == 0) {
    Serial.println(F("PONG"));
  } else if (c[0] != '\0') {
    Serial.print(F("ERR unknown command: "));
    Serial.println(c);
  }
}

void setup() {
  pinMode(OUT_PIN, OUTPUT);
  digitalWrite(OUT_PIN, LOW);
  pinMode(LED_PIN, OUTPUT);
  digitalWrite(LED_PIN, LOW);
  pinMode(BTN_PIN, INPUT_PULLUP);

  Serial.begin(115200);
  Serial.println(F("KVMBRIDGE READY v1"));

  // two quick blinks so you can see it booted
  for (uint8_t i = 0; i < 2; i++) {
    digitalWrite(LED_PIN, HIGH); delay(80);
    digitalWrite(LED_PIN, LOW);  delay(80);
  }
}

void loop() {
  // ---- serial commands ----
  while (Serial.available() > 0) {
    char ch = (char)Serial.read();
    if (ch == '\r') continue;
    if (ch == '\n') {
      cmd[cmdLen] = '\0';
      handleCommand(cmd);
      cmdLen = 0;
    } else if (cmdLen < sizeof(cmd) - 1) {
      cmd[cmdLen++] = ch;
    }
  }

  // ---- optional desk button (works even if both PCs are asleep) ----
  bool reading = digitalRead(BTN_PIN);
  if (reading != btnLastRead) {
    btnChangedAt = millis();
    btnLastRead = reading;
  }
  if ((millis() - btnChangedAt) > BTN_DEBOUNCE_MS && reading != btnLastStable) {
    btnLastStable = reading;
    if (btnLastStable == LOW) doSwitch(F("button"));
  }
}
