# Christmas sounds for the Geely EX5

A small set of Christmas sounds for the app **Custom Profiles** on the Geely EX5 (Flyme Auto): the outside pedestrian sound (AVAS) forward and reverse, the lock sound, and a few inside chimes. Credits and licences: [CREDITS.md](CREDITS.md) (free, non-commercial use).

All files are WAV, 48 kHz, mono, 16-bit, the format Custom Profiles uses, and loudness-matched. Custom Profiles evens out the level of every sound itself; how loud they play is set by its volume settings.

| For | File | Length |
|---|---|---|
| AVAS forward (loops) | `avas-forward-1-jingle-bells-band.wav`: the Jingle Bells chorus, band | 21.3 s |
| AVAS forward (loops) | `avas-forward-2-sleigh-bells.wav`: steady sleigh bells | 10.4 s |
| AVAS reverse (loops) | `avas-reverse-1-carol-of-the-bells.wav` | 2.6 s |
| AVAS reverse (loops) | `avas-reverse-2-jingle-bells-jingle-bells.wav` | 2.7 s |
| Lock | `lock-1-jingle-bells-chime.wav`: bells, "Jingle bells, jingle bells" | 2.4 s |
| Lock | `lock-3-santa-ho-ho-ho.wav`: Santa's "ho ho ho" | 1.3 s |
| Lock | `lock-4-jingle-all-the-way.wav`: as lock-1, up to "...jingle all the way" | 4.8 s |
| Turn signal tick / tock | `turn-tick-bell.wav`, `turn-tock-bell.wav`: a little bell, the tock a fourth lower | 0.15 s |
| Drive mode Eco | `drive-eco-twinkle.wav` | 0.6 s |

## Adding them to the car

You need the app Custom Profiles in the car.

**With [Carstick](https://github.com/carkit-apps/Carstick)** (Windows, and the car's ADB open): click **Christmas sounds**. Then in Custom Profiles: **Sounds → Files & Reset → Scan Music folder**, and go on with step 3.

**Without ADB**, from any computer on the car's Wi-Fi:

1. **Get the files.** On the [front page of this repository](https://github.com/carkit-apps/Carstick): **Code → Download ZIP**, unpack it, and open the folder `extras/christmas-sounds`.
2. **Send them to the car.** In Custom Profiles: **Connectivity → Web console**, switch it on. On the computer, open the address it shows (accept the certificate warning, the car makes its own certificate), log in with the password it shows, open **Sounds** and drop the `.wav` files in.
3. **Choose them.** In Custom Profiles, **Sounds**: the files are in the lists as `Music: <name>`. Pick one for *Exterior (AVAS)* forward and reverse, one for the lock sound, and the chimes you like. Tap **Apply** for each.

To go back, set them to **Default** again, or use **Files & Reset → Reset all cluster sounds**.

- If **Sounds** says "SSH unavailable", Custom Profiles first needs access to the driver's display, which it offers under *System patches*. That changes the display's own software: read what the app says about it and decide for yourself.
- The lock sound stays clean up to about 150 %. Each chime has its own volume (25 % steps), handy for a quieter turn signal.
- With ADB open but no Windows: `adb shell mkdir -p /data/local/tmp/music`, `adb push <file> /data/local/tmp/music/` for each file, then **Sounds → Files & Reset → Scan Music folder**.

## Three more from Mixkit (download them yourself)

Mixkit's free licence lets you use its sounds but not pass the files on, so these three are not in this folder. Get them from Mixkit (free, no account) and load them the same way; Custom Profiles converts and levels them itself, and cuts chimes to their maximum length.

| For | Mixkit sound | Where | Part to use |
|---|---|---|---|
| Lock | "Sleigh bells shaken" | [mixkit.co/free-sound-effects/sleigh-bells](https://mixkit.co/free-sound-effects/sleigh-bells/) | the first 1.35 s |
| Drive mode Normal | "Christmas reveal tones" | [mixkit.co/free-sound-effects/festive](https://mixkit.co/free-sound-effects/festive/) | the first 1.6 s |
| Drive mode Sport | "Santa's quick ho ho ho" (or similar) | [mixkit.co/free-sound-effects/laugh](https://mixkit.co/free-sound-effects/laugh/) | the first 0.95 s |

Note: a melody instead of the standard pedestrian sound may not meet the AVAS rules for public roads where you live.
