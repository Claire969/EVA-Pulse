# Manufacturer database (MAC prefixes)

EVA Pulse names access points after the manufacturer registered for the first bits of their BSSID
("Ruckus AP 01"). The data comes from the **IEEE Registration Authority public listings**, stored here and
read locally at start-up. EVA Pulse never looks up a MAC address on the Internet.

| File | IEEE registry | Prefix length |
|---|---|---|
| `oui.csv` | MA-L (OUI) | 24 bits |
| `mam.csv` | MA-M | 28 bits |
| `oui36.csv` | MA-S | 36 bits |
| `iab.csv` | IAB (legacy) | 36 bits |

**First run (recommended):** when the files are missing, EVA Pulse shows a banner offering to download the
official IEEE listings (HTTPS GET of the four public files only — no MAC address or BSSID is sent). Files are
validated, written through temporary `*.download` files and installed only when all four are valid; existing
data is kept if anything fails (Retry is offered). Location: `MacVendors` next to `EvaPulse.exe`, or
`%LOCALAPPDATA%\Clearcomputing\EVA Pulse\MacVendors` when that folder is read-only. Nothing is downloaded
again once installed; there are no automatic periodic updates.

Manual update / maintenance (optional; Windows PowerShell, from the repository root):

```powershell
powershell -ExecutionPolicy Bypass -File tools\Update-MacVendors.ps1
```

The script downloads the files from `https://standards-oui.ieee.org/` and writes `SOURCE.txt` with the
download date, URLs and SHA-256 hashes. The files are copied next to `EvaPulse.exe` at build time.

Without these files (offline, download declined) EVA Pulse still works: access points are named "Unknown AP 01", "Unknown AP 02"…
and are renamed automatically (once) when the database is installed later.

Licensing note: the IEEE publishes these listings publicly. Check the IEEE terms of use before
redistributing them inside a packaged release (Phase 7).
