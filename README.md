<img src="images/logo-glyph.png" alt="Party Scout logo" width="128" align="right">

# Party Scout

Find parties that match your goals, see who's playing, and keep an eye on friends. Review better matches and join through Party Finder.

## Install

1. In game, open `/xlsettings` and go to **Experimental → Custom Plugin Repositories**.
2. Add `https://raw.githubusercontent.com/Matuno/DalamudPlugins/main/repo.json` and save the settings.
3. Open the plugin installer and search for **Party Scout**.

Open Party Scout with `/partyscout` or the button beside Party Finder. Click the glyph to see matches and controls, or drag it to move your companion.

Watch refreshes the first page of your last public search in the background, even while Party Finder is open. Your current page and filters stay in place. Browse additional pages in Party Finder to include them. Watch pauses in duties and resumes when Party Finder is available again. It gives displayed listings priority for background roster and member data, and contact watch shares the same roster cache. Background requests leave native windows alone. The contacts card also shows nearby contacts whose in-game status shows party membership.

The matches overview shows enabled recruitment flags beside the slot count. Click a listing to open it in Party Finder and see member parses and progress beside the native window. From there, Party Scout can equip a matching saved gear set or leave your current party when you press the corresponding button. Use the game's Join Party button to finish.

For a source build, extract `DalamudUi-source.zip` next to the Party Scout checkout and run `dotnet build -c Release`. Use the archive from the [matching release](https://github.com/Matuno/PartyScout/releases).
