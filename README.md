<p align="center">
  <img src="branding/logo.svg" width="96" height="96" alt="Carstick logo">
</p>

<h1 align="center">Carstick</h1>

<p align="center">
  <strong>An app store for the Geely EX5, on your Windows computer. Over Wi-Fi.</strong><br>
  Install, update and remove apps in the car with one click, copy files, and see the car's screen.
</p>

<p align="center"><a href="https://github.com/carkit-apps/Carstick/releases/latest"><strong>Download Carstick.exe</strong></a></p>

> **Experimental, and not tested in your car.** No car, region or software version is promised to work. The maker of the
> car has nothing to do with it. You use it at your own risk: read [DISCLAIMER.md](DISCLAIMER.md) first. Carstick shows
> the same text at its first start and does nothing before you accept it.

## What you need

- **A computer with Windows 10 or 11.** No Windows? See [Without Carstick](#without-carstick).
- **The car's wireless ADB, already open.** How to open it in your car is outside this project. Carstick looks for port
  5566; for another port, type the address as `address:port`.
- **The car and the computer on the same Wi-Fi**: your home Wi-Fi, or a phone hotspot that both join.

## How to use it

1. Put `Carstick.exe` in a folder of its own and start it. Windows may say that it does not know the app, because it is
   not signed: *More info*, then *Run anyway*.
2. Click **Connect to the car**. Carstick looks for the car on your network. The first time, it installs `scrcpy` (which
   contains ADB) with winget, Windows' own installer. If the car asks "Allow USB debugging?", tick *Always allow* and tap Allow.
3. Click **Install** next to the apps you want. Carstick downloads each one, checks that it is exactly the file it should
   be (SHA-256), installs it, and gives it the permissions it needs.
4. Open each app once in the car. Carkit and AutoCam ask you to accept their terms first.

## The apps

| App | What it is |
|---|---|
| [Carkit](https://github.com/carkit-apps/Carkit) | Charge limit, Android Auto without restrictions for the passenger, comfort, lights, 360° view looks, loudspeaker, Home Assistant |
| [AutoCam](https://github.com/carkit-apps/AutoCam) | A dashcam with the car's own four cameras, with a sentry mode |
| [AutoTether](https://github.com/carkit-apps/AutoTether) | Your phone's internet in the car while Android Auto runs, wireless or with the cable. It also needs its app on the phone; for iPhones there is a [separate project](https://github.com/carkit-apps/AutoTether#iphone) |
| [Boom Buds](https://github.com/boom-buds/boom-buds) | Game: a fan remake of Atomic Bomberman |
| [Capsule Reloaded](https://github.com/capsule-reloaded/capsule-reloaded) | Game: a remake of the puzzle game Capsule SE |
| Pong Wars Reloaded | Game: Day against Night, from [Pong Wars](https://github.com/vnglst/pong-wars) by Koen van Gilst |
| [NewTube](extras/newtube/) | YouTube for a touch screen, [by aleixrodriala](https://github.com/aleixrodriala/newtube), changed for the car |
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

## Does it need Carkit?

No. Carstick works with any car whose wireless ADB is open. If you open ADB yourself, nothing else is needed.

With Carkit there is one extra. ADB has no password on this car, so anyone on the same Wi-Fi can use it. Carkit can keep it
closed and open it only when Carstick asks with a secret key:

1. Install Carkit, open it, and enter your home Wi-Fi's name on its page *Home Wi-Fi*.
2. On its page *ADB access*, choose *When Carstick asks*.
3. While ADB is still open, click **Disconnect** and **Connect to the car** once more. Carstick then fetches the key and
   keeps it in `Carstick.config\adb-key.txt`. Do not share that file.

Without Carkit, Car look cannot read the gear and asks you whether the car is in P.

## Without Carstick

The APK files are on the *Releases* pages: [this one](https://github.com/carkit-apps/Carstick/releases/latest) for Capsule
Reloaded, Pong Wars Reloaded and NewTube, and the pages in the table above for the others. Install them any way you like, for
example with ADB on a Mac or Linux:

```
adb connect <the car's address>:5566
adb install -r --user 10 <file>.apk
```

`10` is the Android user that the EX5's screen runs as. Then open Carkit and AutoCam while ADB is still open: *Give them
now* and *Allow all* give them their permissions.

## What it sends

Nothing about you or the car. Carstick talks to the car on your own network, to GitHub (the apps you install, and once a week
whether there is a new Carstick, which you can switch off), and to winget for the helper programs. Its settings and log are
in `Carstick.config` next to the exe, and the downloaded apps too. To remove Carstick, delete the exe and that folder.

## If something goes wrong

- **The car is not found**: check that ADB is open and that both are on the same Wi-Fi. Guest networks often keep devices
  apart. Try typing the car's address.
- **An install is refused**: Carstick says why, with Android's own answer. "Signed with a different key" means that another
  build of the same app is there: uninstall that one first (its data goes with it).
- **ADB is closed again** after a restart or a software update of the car: open it again.
- More is in `Carstick.config\carstick.log`. It contains addresses on your network: read it before you share it.

## Build

Windows, the .NET SDK, and Go for the small file server that runs in the car: `.\build.ps1` makes `Carstick.exe`. The
library is [apps/catalog.json](apps/catalog.json). A set-up command in it can only be a permission, special access or battery
exception for the app itself, a message to the app itself, or a named Android setting; Carstick refuses anything else.

## Licence

[MIT](LICENSE). The apps have licences of their own, and so do the [Christmas sounds](extras/christmas-sounds/CREDITS.md) (free, non-commercial use). Geely, EX5, Android Auto, YouTube, Waze and the other names belong to
their owners, and are used here only to say what Carstick works with.
