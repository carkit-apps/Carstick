<p align="center">
  <img src="branding/png/logo-256.png" width="104" height="104" alt="Carstick icon">
</p>

<h1 align="center">Carstick</h1>

<p align="center">
  <strong>An app store for the Geely EX5, on your Windows computer.</strong><br>
  Install, update and remove apps in the car with one click, over Wi-Fi.
</p>

<p align="center"><a href="https://github.com/carkit-apps/Carstick/releases/latest"><strong>Download Carstick.exe</strong></a></p>

<p align="center">Apps for the EX5: <strong>Carstick</strong> · <a href="https://github.com/carkit-apps/Carkit">Carkit</a> · <a href="https://github.com/carkit-apps/AutoCam">AutoCam</a> · <a href="https://github.com/carkit-apps/AutoTether">AutoTether</a></p>

<p align="center">
  <img src="docs/carstick.png" width="80%" alt="The Carstick window: Connect to the car, and a list of apps with an Install button next to each">
</p>

> **Experimental, and not tested in your car.** It may not work in yours, and you use it at your own risk: read [DISCLAIMER.md](DISCLAIMER.md) first.

## Get started

> **Before you start:** your car has to accept apps from a computer. That setting is called *wireless ADB*, and you open it in the car yourself. How to do that is not part of this project: owners' groups for the EX5 are the place to ask.

1. **Download** [Carstick.exe](https://github.com/carkit-apps/Carstick/releases/latest) on a computer with Windows 10 or 11, put it in a folder of its own and start it. If Windows says that it doesn't know the app, click *More info*, then *Run anyway*.
2. **Connect:** put the car and the computer on the same Wi-Fi, at home or on a phone's hotspot, then click **Connect to the car**. If the car asks "Allow USB debugging?", tick *Always allow* and tap *Allow*.
3. **Install:** click **Install** next to the apps you want.
4. **In the car**, open each new app once.

The first time, Carstick also gets the helper program `scrcpy` with Windows' own installer. For updates, open Carstick again and click **Update**.

## The apps

Made to go together. Take one, or all of them.

| | | |
|---|---|---|
| <a href="https://github.com/carkit-apps/Carkit"><img src="https://raw.githubusercontent.com/carkit-apps/Carkit/main/docs/icon.png" width="56" alt=""></a> | **[Carkit](https://github.com/carkit-apps/Carkit)** | Everyday extras: charge limit, Android Auto that reconnects by itself, cooling, lights, loudspeaker, Home Assistant. |
| <a href="https://github.com/carkit-apps/AutoCam"><img src="https://raw.githubusercontent.com/carkit-apps/Carstick/main/apps/icons/public/autocam.png" width="56" alt=""></a> | **[AutoCam](https://github.com/carkit-apps/AutoCam)** | A dashcam with the four cameras your car already has. It records by itself when you drive. |
| <a href="https://github.com/carkit-apps/AutoTether"><img src="https://raw.githubusercontent.com/carkit-apps/AutoTether/main/docs/icon.png" width="56" alt=""></a> | **[AutoTether](https://github.com/carkit-apps/AutoTether)** | Your phone's internet on the car's screen, while Android Auto runs. |

Also in Carstick:

| App | What it is |
|---|---|
| [Boom Buds](https://github.com/boom-buds/boom-buds) | Game: a fan remake of Atomic Bomberman |
| [Capsule Reloaded](https://github.com/capsule-reloaded/capsule-reloaded) | Game: a remake of the puzzle game Capsule SE |
| [Pong Wars Reloaded](https://github.com/mayerwin/pong-wars-reloaded) | Game: Day against Night, from [Pong Wars](https://github.com/vnglst/pong-wars) by Koen van Gilst |
| [NewTube](https://github.com/carkit-apps/newtube-for-car) | A touch app for YouTube, [by aleixrodriala](https://github.com/aleixrodriala/newtube), sized for the car's screen |
| [DLB Charging](https://github.com/eucalyptussoftware/Charging_Controller) | Charging current that follows your home's spare power, by EucalyptusSoftware |

For **Geely EX5 Helper**, **Waze**, **DzB Desktop Icons** and **EVCC**, Carstick opens the page of whoever publishes them:
they are not ours to hand out. Download the file there, then use **Install APK file...** (or drop it on the window).

Any other APK installs the same way.

## What else it does

- **Open car files**: the car's storage as a drive in Windows Explorer. It installs WinFsp and SSHFS-Win the first time.
- **Show car screen**: the car's screen in a window, with mouse and keyboard.
- **Car look**: another colour or pattern for the 3D car of the 360° view, or Santa's sleigh. It needs root through ADB
  (`su 0`) and lasts until the car restarts. Only in P. If your car gives no root, the button is greyed out and says so.
- **Christmas sounds**: copies a set of sounds to the car for the app Custom Profiles (outside sound, lock sound, indicators).
  You then choose them in that app: [how, and who made them](extras/christmas-sounds/).

## Help

- **The car is not found**: check that ADB is open and that both are on the same Wi-Fi. Guest networks often keep devices
  apart. Try typing the car's address.
- **An install is refused**: Carstick says why, with Android's own answer. "Signed with a different key" means that another
  build of the same app is there: uninstall that one first (its data goes with it).
- **ADB is closed again** after a restart or a software update of the car: open it again.
- More is in `Carstick.config\carstick.log`. It contains addresses on your network: read it before you share it.
- **Signatures**: some cars accept only apps signed with a key they know. Such a car may refuse an app that others accept.

## Without Carstick

The APK files are on the *Releases* pages: [this one](https://github.com/carkit-apps/Carstick/releases/latest) for Boom Buds,
Capsule Reloaded and Pong Wars Reloaded, and the pages in the tables above for the others (NewTube's explains how to make its
file). Install them any way you like, for example with ADB on a Mac or Linux:

```
adb connect <the car's address>:5566
adb install -r --user 10 <file>.apk
```

`10` is the Android user that the EX5's screen runs as. Then open Carkit and AutoCam while ADB is still open: *Give them
now* and *Allow all* give them their permissions.

## ADB on request

Carstick doesn't need Carkit. If you open ADB yourself, nothing else is needed. With Carkit there is one extra. ADB has no password on this car, so anyone on the same Wi-Fi can use it. Carkit can keep it
closed and open it only when Carstick asks with a secret key:

1. Install Carkit, open it, and enter your home Wi-Fi's name on its page *Home Wi-Fi*.
2. On its page *ADB access*, choose *When Carstick asks*.
3. While ADB is still open, click **Disconnect** and **Connect to the car** once more. Carstick then fetches the key and
   keeps it in `Carstick.config\adb-key.txt`. Do not share that file.

Without Carkit, Car look cannot read the gear and asks you whether the car is in P.

## What it sends

Nothing about you or the car. Carstick talks to the car on your own network, to GitHub (the apps you install, and once a week
whether there is a new Carstick, which you can switch off), and to winget for the helper programs. Its settings and log are
in `Carstick.config` next to the exe, and the downloaded apps too. To remove Carstick, delete the exe and that folder.

## Build

Windows, the .NET SDK, and Go for the small file server that runs in the car: `.\build.ps1` makes `Carstick.exe`. The
library is [apps/catalog.json](apps/catalog.json). A set-up command in it can only be a permission, special access or battery
exception for the app itself, a message to the app itself, or a named Android setting; Carstick refuses anything else.

## Licence

[MIT](LICENSE). The apps have licences of their own, and so do the [Christmas sounds](extras/christmas-sounds/CREDITS.md) (free, non-commercial use). Geely, EX5, Android Auto, YouTube, Waze and the other names belong to
their owners, and are used here only to say what Carstick works with.
