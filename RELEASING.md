# Making a UO Shard Manager release

Owners' `update.cmd` installs the newest GitHub release of this repository: GitHub's own source zip of the tagged commit, so there's nothing to build or upload.

1. **ModernUO changes (optional).** Bring them in, then build and test:
   `git subtree pull --prefix=server https://github.com/modernuo/ModernUO main --squash`
   Check UO Shard Manager's three hooks survived (`Distribution/Data/assemblies.json`, `ModernUO.slnx`, `Projects/Server/Mobiles/Mobile.Messages.cs`).
2. **Test.** `dotnet build server -c Release`, the host tests (`dotnet test server/Projects/ClaudeUO.Host.Tests -c Release`), and a run of `setup.cmd` / `start.cmd` in a scratch copy.
3. **Version.** Put the new version in `version.txt`: the date, `YYYY.MM.DD` (add `.2` for a second release that day). Versions compare as text, so keep the zero-padding.
4. **New `uosm.json` settings** must have defaults in code (`Setup.Config`): owners keep their old `uosm.json`. Say in the notes when a new line is worth adding.
5. **Commit, tag and release.** Tag `vYYYY.MM.DD`, then make a GitHub release from that tag. Its description is what owners see before they say yes, so write it for them: what's new, and anything they need to do.

`tools/update-source.txt` holds the address the updater and the panel check:
`https://api.github.com/repos/<owner>/<repository>/releases/latest`
