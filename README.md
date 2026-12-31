# XIV Narrator
Windows only. Commands: /narrator, /narrator stop, /narrator toggle

## Install through a custom repository
1. Upload these files to https://github.com/ErdbeerHolz/XIV-Narrator (it must be PUBLIC), keeping `.github/workflows/build.yml` at that path.
2. Open the Actions tab and wait for "build" to go green (or run it manually).
3. In game: /xlsettings > Experimental > Custom Plugin Repositories, add
   https://github.com/ErdbeerHolz/XIV-Narrator/releases/latest/download/repo.json
   Click +, then Save.
4. /xlplugins > search "XIV Narrator" > Install.

## Or build locally
Install the .NET 10 SDK, run `dotnet build -c Release`, then add the full path of
bin/x64/Release/XivNarrator.dll under /xlsettings > Experimental > Dev Plugin Locations.

To release a change, raise <Version> in XivNarrator.csproj, or Dalamud won't offer the update.

## AI narrator
In /narrator, click "Download AI narrator" once. It fetches Piper and the en_GB "Alan" voice, then works offline.
Without it, Windows voices are used. Speed and Volume apply to both.
