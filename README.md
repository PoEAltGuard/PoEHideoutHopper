# PoE Hideout Hopper

Press **F6** anywhere – even in game – and your open Path of Exile trade search
clicks **Travel to Hideout** on the next listing. One press = one listing.

## Setup (once, ~2 minutes)

1. **Download [HideoutHopper.exe](https://github.com/PoEAltGuard/PoEHideoutHopper/releases/latest/download/HideoutHopper.exe)**
   and put it anywhere (e.g. your Desktop). Double-click it.
   - Windows may say *"Windows protected your PC"* – click **More info → Run anyway**
     (the app isn't code-signed).
   - A gold **H** icon appears in the tray (bottom-right, maybe under the **^** arrow).
2. **Install [Tampermonkey](https://www.tampermonkey.net/)** in your browser (Firefox or Chrome).
3. **Right-click the H icon → "Install browser script (Tampermonkey)"** → click **Install**.
4. Open your trade search on pathofexile.com. A small panel appears bottom-right;
   its dot turns **green** when everything is connected.

Tip: right-click the H icon → **Start with Windows** so you never have to launch it again.

## Use

| Key | What it does |
|---|---|
| **F6** | Travel to the next listing's hideout |
| **F7** | Reset – start again from the top of the list |
| **F8** | Pause / resume |

Sounds while in game: high beep = success, low beep = failed (sold/unavailable),
two low beeps = no listings left.

Change keys: double-click the H icon (or right-click → *Change hotkeys…*), click a box, press the new key.

## Good to know

- Keep the trade tab as the selected tab in your browser. The browser can sit behind the game, but don't minimise it.
- Each listing is used once. Done = green bar, failed = red, skipped (no button) = grey.
- While the app runs, F6/F7/F8 are reserved for it and won't reach the game or other apps.
- With several trade tabs open, only the one you clicked last reacts.
- Exit: right-click the H icon → **Exit**.

## Troubleshooting

| Problem | Fix |
|---|---|
| Panel says **app not running** | Start HideoutHopper.exe |
| Pressing F6 gives a warning *"Trade page not connected"* | Open/refresh your trade search; make sure the script is enabled in Tampermonkey |
| *"hotkeys could not be set"* | Another program uses that key – pick a different one |
| *"Port 47321 is already in use"* | The app (or the Python helper) is already running |

---

## For developers

| Path | What it is |
|---|---|
| `poe-hideout-hopper.user.js` | Userscript – finds listings, clicks the button, shows the panel. Auto-updates from this repo. |
| `app/HideoutHopper.cs` | Tray app source (C#, .NET Framework 4.8 – preinstalled on Windows 10/11) |
| `app/build.ps1` | Builds `dist/HideoutHopper.exe` with no extra installs |
| `hotkey_helper.py` | Python alternative to the exe (same protocol), config in `hotkey_config.json` |

Build:
```powershell
powershell -ExecutionPolicy Bypass -File app\build.ps1
```

Protocol (127.0.0.1:47321): `GET /poll?after=N` long-polls hotkey events,
`GET /status`, `POST /feedback {"result","message"}` triggers the beep.
App settings live in `%APPDATA%\HideoutHopper\settings.ini`.
