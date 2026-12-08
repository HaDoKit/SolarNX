[Русский](troubleshooting.md) | **English**

# Troubleshooting

## PC not found on the network

- Are the PC and the Switch on the same network?
- Guest Wi-Fi and the router's "client isolation" mode stop devices from seeing each other.
- Check Windows Firewall: the SolarNX installer allows it on **private** networks only. If your network
  is marked Public, mark it Private or allow SolarNX through the firewall.
- Is SolarNX running on the PC?
- If the search still fails, type the Switch's address (shown at the bottom of the SolarNX menu on the
  Switch) into the **Client IP** field on the PC.

## No connection

- Check that the **Client IP** field contains the address shown at the bottom of the
  SolarNX menu on the Switch.
- The PC and the Switch must be on the same network. Guest networks and the router's "client
  isolation" mode stop devices from seeing each other.
- SolarNX must be open on the Switch (menu or game), and Start streaming
  must be clicked on the PC.
- After you pick a mode on the Switch, connecting can take a few seconds.

## Internet mode doesn't connect (experimental)

- The status line in the Switch menu tells why: "PC address not found", "waiting for the
  PC" (the PC doesn't answer), "not paired" (the Switch isn't paired with this PC, or the PC forgot it),
  "pairing - open it on the PC first" (open **Pair Switch…** on the PC).
- Without a rendezvous server, check that **UDP** port 19010 (not TCP) is forwarded on the PC's router.
  In any setup, Windows Firewall must let SolarNX through.
- The mode on the Switch takes effect after restarting the app.
- If your provider gives you a shared address (CGNAT), port forwarding won't help - use your own
  [rendezvous server](server.en.md) with relaying.

## Black screen on the Switch

- **The game is minimized on the PC.** A minimized window produces no picture; restore it.
- **A library game is in exclusive fullscreen mode.** In its settings, clear the
  Show only the game window on the Switch checkbox, or
  switch the game to windowed or borderless mode.
- **The picture is already cropped or shifted on the PC itself.** This is often caused by Windows
  compatibility flags: in the game exe's properties → Compatibility → Change high DPI settings, clear
  "Override high DPI scaling behavior". If the game is fully visible on the PC, it will look the same
  on the Switch.
- The game is protected from screen capture. In Steam mode the log shows `EXCLUDED FROM CAPTURE`.
  There is no way around this.

## Artifacts, "smeared" picture

If the picture briefly "smears", like water running down glass, and then recovers, video packets are
being lost.

- Lower the **bitrate** or turn on **adaptive bitrate**.
- Set **30 frames per second**: at the same bitrate, each frame gets twice as much data.
- Use 5 GHz Wi-Fi and keep the Switch closer to the router. It's better to connect the PC to the
  router with a cable.

## Controls don't work in the game

- The game window must be active on the PC. SolarNX activates it at launch, but if you click another
  window on the PC, some games stop accepting the gamepad; click back into the game.
- Make sure the ViGEmBus driver is installed (Settings → Drivers).
- Buttons are swapped (A/B, X/Y): press Y in the Switch main menu, or toggle the Switch layout option in
  the PC settings.

## Steam

- The Steam button is **−** and **+** pressed together.
- Big Picture comes back by itself after you quit a game. If it stops responding to input, hold − for
  3 seconds to go back to the menu, then choose Steam again.

## Audio

- Everything playing on the PC's default audio output device is sent.
- If there is no sound, check that the game plays audio on the default device.

## Logs

- **PC:** `SolarNX.log` next to `SolarNX.exe`. It is overwritten each time the program starts.
- **Switch:** the console app does not save logs.

When you report a problem, attach `SolarNX.log` and describe what you were doing at the time.
