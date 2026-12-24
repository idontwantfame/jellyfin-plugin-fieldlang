# Field Language

Jellyfin plugin that pulls individual metadata fields in different languages.

This is [idontwantfame's fork](https://github.com/idontwantfame/jellyfin-plugin-fieldlang) of
[rbcetin's original Field Language plugin](https://github.com/rbcetin/jellyfin-plugin-fieldlang).
Credit to **rbcetin** for the original plugin and scheduled-task architecture. This fork adds
server-stored original titles, safety/recovery tools, regression tests, and automated releases.
The original MIT copyright notice is preserved in [LICENSE](LICENSE).

Jellyfin's metadata language is one setting per library: everything comes back in one language or
nothing does. This lets you keep titles in English while descriptions come in Turkish, or any other
combination, set per library and per item type.

## Fields

| Item type | Fields |
|---|---|
| Movie, Series | Title, **Display title rules**, Description, Tagline, Genres |
| Season, Episode | Title, Description |

Limited to what TMDb returns per language. Season and episode payloads only carry name and overview.

If TMDb has no data for a field in the language you asked for, the existing value is kept rather
than blanked, and the field is not locked. That includes two cases in which TMDb answers with
something else instead: the original title of an untranslated movie or series, and generic names
such as "Episode 5", which never replace a real name.

Seasons and episodes are found by their number in TMDb's aired order. They are left alone when the
series uses another display order in Jellyfin (such as DVD or absolute order), and so is a file
that contains several episodes.

If an item is in several libraries, the first library in the plugin's settings that has a rule for a
field decides about that field.

## Original titles

### Generic source-to-target title rules (2.3.0.0)

Under Rules, choose an action for each original source language: Keep current title, Use original
 title, or Use translated title. Translated titles accept any supported two-letter TMDb target
language, optionally with a region: `en`, `pl`, `fr`, `ja`, `pt-BR`. The default action has the same
choices for unlisted known sources. For example, keep English-source titles, use Polish originals,
translate Japanese to English, or translate French to Polish. Every administrator can choose their
own source/target combinations.

Translations are read explicitly from TMDb's translation records. A missing translation leaves the
current title alone; a provider fallback in another language is not used as a translation. A region
selects the preferred translation, with other regions of that same language as fallback. Bare `en`
prefers GB then US. Original-title actions still prefer the server's own OriginalTitle. Unknown
source languages always keep the current title.

Save, preview and approve once to cover later imports on scheduled runs. Changing an action or target
invalidates the affected approval. Existing 2.2 approvals are retained when no translation targets
are configured. Native and translated actions share durable backups, manual-edit protections and
rollback. Descriptions, audio preferences and media filenames are unaffected.

### Display-title language rules (2.2.0.0)

To reuse display-title settings, enable display-title rules in the destination movie or series
and choose **Copy display-title rules from**. Copying replaces that destination’s display-title
conditions with the source’s current values, including unsaved edits. The copies are independent;
save and run a new preview before approving the destination. Other field rules are unchanged.

Under **Rules → your library → Movie/Series → Display title rules**, enable **Choose by original
language** to decide which source languages should use original display titles:

| Original language | Display-title action |
|---|---|
| Polish (`pl`) | Use original title |
| Japanese (`ja`) | Keep current title |
| Other known languages | Keep current title (configurable) |
| Unknown language / failed TMDb request | Always keep current title |

Add/remove languages independently for each library and item type. Use two-letter ISO 639-1
codes; matching ignores case and surrounding spaces. Conflicting duplicate decisions keep the
current title. The source is TMDb's `original_language`, independent of dubbed audio, subtitles,
the client UI language, or the library's preferred metadata language. A configured TMDb API key
and provider ID are required for conditional rules even when Jellyfin already stores an original
title. Failed lookups are retried on a subsequent run.

New rules start with the example above. Existing 2.1 rules keep their original all-language behavior
until you enable language conditions. Save, preview, and approve the reviewed rules and future
imports once; later matching imports are handled on the next scheduled run. Change the task's
schedule in Jellyfin if daily is too slow. Changing language decisions revokes the old approvals
and requires another preview. Reordering rows or changing code capitalization does not revoke them.

**Keep current title** stops further writes; it does not undo an earlier conversion or release its
title lock. The existing rollback tool restores plugin-owned titles when needed. Manual titles,
full metadata locks, explicit sort titles, descriptions, artwork, media paths, and watched state
retain the protections described below. Turning conditions off restores the all-language rule and
also requires a fresh approval. It does not silently broaden an approved Polish-only rule.

For movies and series, enable **Display title rules** instead of entering a language code. This is a
per-item rule: it uses Jellyfin's valid populated `OriginalTitle` first, then TMDb's `original_title`
(movie) or `original_name` (series) through the item's TMDb provider id. It falls back to the
existing display title when neither source has a usable value. Episodes are intentionally excluded:
their original-title metadata is not reliable enough to change a server title safely.

This changes the Jellyfin server's `Name`, so native clients such as Neptune see it; it is not a
web UI overlay. An explicitly configured Jellyfin sort title is preserved. Otherwise Jellyfin's
normal sort title follows the changed display title, keeping title and alphabetical browsing
consistent.

Before enabling the scheduled task across a library, use **1. Save and preview changes** on the
plugin page. It lists every configured movie/series, its current and proposed
title, and the source/reason without writing metadata. The preview runs on the server and shows its
progress, so a large library may take longer than one web request. Saving a new rule does **not**
approve it: the scheduled task will skip its original titles until you explicitly approve selected
samples or the reviewed libraries. Previews expire after 30 minutes or after settings change.
Check representative Polish, English, and other-language samples through Jellyfin's API and Neptune
before approving the libraries and future imports. Sample application changes only titles/locks,
even if descriptions or other fields have separate language rules configured. A sample approval
covers the title you reviewed: if TMDb proposes a different one later, that title needs a new
approval.

Each changed title is journaled in the plugin configuration with its prior display and explicit
sort title and the plugin's title-lock ownership. The journal entry is on disk **before** the item
write, and interrupted applications and rollbacks can resume safely (see
[Files on the server](#files-on-the-server)). Dashboard configuration saves cannot
replace the server's journal with an older copy. Entries of items that have been missing from
Jellyfin for more than 30 days are removed.
Reapproving a rule during an interrupted rollback does not discard recovery state; pending rollback
blocks title application until it finishes and is not classified as a manual title edit.
Sample approvals survive unchanged saves, library renames, API key changes, and edits to unrelated
field rules. Removing an approving original-title rule revokes approvals for its samples.

**Rollback display titles** (under **Advanced**) revokes approvals, removes the display-title rules,
and restores titles still owned by Field Language. It removes only title locks recorded as added by
the plugin, leaves all unrelated locks in place, and preserves subsequent manual sort edits. Later
manual display-title edits are skipped and their backups retained in the plugin configuration for
manual recovery. A title that Jellyfin cannot save is counted as failed and does not stop the
others; run the rollback again for it. When it is not certain who locked a title, for example after an
interrupted rollback, the lock stays. Legacy backups without recorded lock ownership retain their
locks conservatively.

Original title takes precedence over a fixed-language Title rule; saving the configuration removes
the conflicting Title rule. Original-title management **always locks Name**. Existing title locks
or fully locked items are skipped on the first run to protect deliberate manual titles. A full item
lock added later blocks both title application and rollback; the retained backup can be restored
after you unlock the item and deliberately retry rollback. Already-correct
original titles are journaled and locked too; subsequent runs perform no item writes. If the title
changes, its provider identity changes, or its lock is removed, management is suspended and the
current title is preserved. A changed title alone cannot reliably distinguish a provider refresh
from a person's edit, so the plugin does not automatically overwrite either after protection is lost.
The preview lists these suspended titles under **Advanced**. Select them and use **Manage selected
titles again** to continue: the current title then becomes the one a rollback restores.

If you replace display-title rules with a fixed-language Title rule, the Title rule takes over and the
journal entries of the affected titles end. Use the rollback first if you want the old titles back.

Suggested rollout:

1. Enable the rule in one library and use **1. Save and preview changes**. The preview is read-only.
2. Open **Advanced**, select a few Polish, English, and other-language rows and use **Apply selected samples**.
3. Confirm the server `Name` using your user's item endpoint, `GET /Users/{userId}/Items/{itemId}`, and open the same item in Neptune. Verify descriptions and artwork remain unchanged.
4. Run a normal metadata refresh on the samples and repeat the task; the locked titles should remain unchanged. Edit one sample title manually and verify the next run preserves your edit.
5. Run another preview, then use **2. Approve and apply now**. It approves the reviewed libraries and future imports, and starts the scheduled task. Import one new item and run the task again to verify the same per-item treatment.
6. If the result is not wanted, use **Rollback display titles**. It restores recorded titles without touching media files, paths, watch state, artwork, or descriptions, and prevents the next task from reapplying the rule.

Administrator API tools, which all require Jellyfin administrator authentication:

| Request | Effect |
|---|---|
| `POST /FieldLang/OriginalTitles/DryRun` | Returns a `Token` and review rows when the preview is complete. |
| `POST /FieldLang/OriginalTitles/DryRun/Start` | Starts the same preview in the background and returns its `Id`. |
| `GET /FieldLang/OriginalTitles/DryRun/Progress/{id}` | Returns `State`, `Processed` and `Total`, and finally the review in `Result`. |
| `POST /FieldLang/OriginalTitles/Approve` | Accepts `{ "Token": "...", "ItemIds": ["..."], "ApproveLibraries": false }` for up to 50 immediate samples, or `ApproveLibraries: true` to authorize the reviewed scopes and future imports. |
| `POST /FieldLang/OriginalTitles/Resume` | Accepts `{ "ItemIds": ["..."] }` and manages suspended titles again. |
| `POST /FieldLang/OriginalTitles/Rollback` | Revokes approvals and restores safe entries. Returns `Restored`, `Skipped` and `Failed`. |

The plugin itself writes no files next to your media. If a library has Jellyfin's NFO metadata saver
enabled, Jellyfin may update the NFO file of a changed item, as it does after any other edit.

## Requirements

- Jellyfin 12.x (plugin 2.x) or Jellyfin 10.11.x (plugin 1.x)
- A TMDb API key (free, v3). Jellyfin's own key is compiled into the server assembly and can't be
  reached from a plugin.

## Install

### Build from source (2.5.0.0)

For normal installation, use the published releases and Jellyfin catalogue below. To try an
unreleased source build, follow these manual steps or download a tested Actions artifact.

1. Build the DLL using the commands in [Build](#build).
2. Stop Jellyfin and back up its server data/appdata, including the plugin configuration containing
   settings and title rollback records.
3. Locate Jellyfin's existing `plugins` directory. On Unraid, use your container's appdata mapping;
   the exact path depends on the container image and its configuration.
4. Move existing Field Language version folders outside `plugins` as a backup. Preserve its
   configuration XML; do not delete the plugin configuration directory.
5. Create `Field Language_2.5.0.0` inside `plugins` and copy
   `Jellyfin.Plugin.FieldLang/bin/Release/net10.0/Jellyfin.Plugin.FieldLang.dll` into it.
   Copy only this plugin DLL, not Jellyfin's own DLLs from the build output. To show the logo,
   also copy `Jellyfin.Plugin.FieldLang/logo.png` and set `imagePath` to `logo.png` in the
   plugin folder's `meta.json`. Ensure the Jellyfin
   container user can read the folder and DLL.
6. Start Jellyfin, check its startup logs and Dashboard → Plugins, then follow the sample-first
   rollout in [Original titles](#original-titles). Live Jellyfin 12.1/Neptune validation is still required.

### Published releases

Dashboard → Plugins → Repositories → add:

```
https://raw.githubusercontent.com/idontwantfame/jellyfin-plugin-fieldlang/main/manifest.json
```

Then install Field Language from the catalogue and restart.

Or do it by hand: unzip the [release](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/releases)
into `<config>/plugins/Field Language_<version>/` and restart.

The fork retains the original plugin GUID, so it replaces Field Language rather than installing a
second independent plugin. Do not leave multiple active copies installed. Historical catalogue
entries still point to the original author's release assets; new releases point to this fork.

Either way, finish in Dashboard → Plugins → Field Language: paste your TMDb key, expand a library,
and configure the fields you want. For display titles, enable **Display title rules**, choose source
languages and actions/targets, save, preview, and approve the reviewed rules and future imports.
For descriptions and other per-field rules, enter the desired metadata language and save.

Rules are applied by the **Apply per-field metadata languages** scheduled task, which runs daily.
Run it from Dashboard → Scheduled Tasks to apply a change immediately. The task fails with a message
when TMDb rejects the key or does not answer ten requests in a row; the next run continues. The
number of updated items, and why others were left alone, is in the Jellyfin log.

## Locking

Language rules have a lock toggle, on by default. Original-title rules always lock the title.
Locking pins the field so Jellyfin's normal metadata
provider stops overwriting it. Unlocked, the provider rewrites it on every refresh and the next task
run puts it back, so the wrong language shows in between.

The plugin remembers which locks it set and what it wrote. On the next run it releases its own locks
when you untick **lock**, remove the rule or remove the library from the settings. The locks of
display-title rules are released by the rollback instead.

A field that you locked yourself, or edited after the plugin wrote it, is yours: the plugin neither
changes nor unlocks it. Unlock the field in Jellyfin's metadata editor to hand it back.

Versions before 2.5 did not record their locks. During the first complete run after an update, a lock
on exactly the text that the rule asks for counts as the plugin's own. Other old locks look like
yours and are kept.

Tagline has no lock in Jellyfin and always works the unlocked way.

## How it works

Everything runs from the scheduled task, which rewrites the mapped fields after the normal providers
have finished.

It is deliberately not an `IRemoteMetadataProvider`. That's the obvious design and it doesn't work.
`MetadataService.ExecuteRemoteProviders` merges with:

```csharp
if (replaceData || target.Genres.Length == 0) { target.Genres = source.Genres; }
```

A provider ordered after TMDb only overwrites a populated field when `replaceData` is true, which
means manual full refreshes only. On the scheduled refreshes that do most of the work it does
nothing at all. Running separately avoids provider ordering entirely.

The task only writes when a value or a lock actually differs, so re-running it over a correct library
costs no database writes. It does ask TMDb again on every run, because translations change: once per
movie, series and season for each language. Each item is read again right before it is changed, so an
edit made while the task runs is not lost.

### Files on the server

Everything is in Jellyfin's `plugins/configurations` folder:

| File | Content |
|---|---|
| `Jellyfin.Plugin.FieldLang.xml` | Settings, TMDb key, approvals, title journal and the plugin's locks |
| `Jellyfin.Plugin.FieldLang.xml.bak` | The previous version. It is restored when the file above is damaged; display-title rules then need a new approval. |
| `Jellyfin.Plugin.FieldLang.xml.unreadable` | A copy of a damaged file, for manual recovery |
| `Jellyfin.Plugin.FieldLang.pending/` | Changes of single items since the last save. They are merged at the end of a run, or at the next start after a crash. |

Include all of them in a backup. All but the last contain the TMDb key, and the `.bak` and
`.unreadable` files can still contain an earlier one after you replace it.

## Adding a field

One entry in `FieldCatalog`, which carries the field's id, label, lock field and how to copy the
value onto an item. The config page renders itself from that catalog over `GET /FieldLang/Schema`,
so there's no UI to update.

## Build

With the .NET 10 SDK installed, from the repository root:

```bash
dotnet build Jellyfin.Plugin.FieldLang/Jellyfin.Plugin.FieldLang.csproj -c Release
```

Or build using Docker:

```bash
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet build Jellyfin.Plugin.FieldLang/Jellyfin.Plugin.FieldLang.csproj -c Release
```

Output lands in `Jellyfin.Plugin.FieldLang/bin/Release/net10.0/`.

Local builds map source paths to `/_/FieldLang` so the DLL's debug metadata does not expose the
developer's home directory. Generated `dist/` and `dist-*/` release folders are ignored by Git.

Run the executable regression suite (no additional test framework required):

```bash
dotnet run --project tests/FieldLang.SafetyTests.csproj
```

It exercises the plugin's actual applier and administrator endpoints with mocked Jellyfin storage
and TMDb responses: approval gating, sample isolation, Polish/English/other-language titles,
movies/series, original-title precedence, idempotency, manual locks/edits, missing data, lock swaps,
interrupted writes/rollbacks, stale settings saves, rollback sorting, and approval revocation.
Configuration saves use real XML files in a temporary directory, and plugin reloads verify that
Unicode titles, pending-write/rollback markers, and approvals survive disk serialization.
Timeout regressions verify that the scheduled task continues to later items while real cancellation
still propagates. Lookups finish before metadata edits, and regressions cover full metadata locks
and unrelated field locks added during those lookups, plus rule reapproval during interrupted rollback.
Temporary test files are removed when the test process finishes normally.

`tests/Regressions` contains one test or more for each corrected defect of the 2.5 audit. They run in
the same command, against a stand-in server that keeps stored and cached items apart as Jellyfin does.
The settings page has its own tests, which need Node.js and Chrome or Chromium:

```bash
node --test tests/test_config_page.js   # CHROME=/path/to/chrome if it is not found
```

This suite does not replace live Jellyfin 12.1/Neptune validation on the target server.

The working build is **2.5.0.0**, described in [CHANGELOG.md](CHANGELOG.md). The repository manifest
continues to list existing published releases until the release workflow publishes new assets.

## GitHub builds and releases

[Build and release](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/actions/workflows/build.yml)
runs on pushes to `main`, pull requests, version tags, and manual requests. It builds with .NET 10,
runs the metadata safety suite and release-tooling tests, tests the settings page in a browser,
and uploads a `field-language` artifact. Download that artifact from the Actions run; inside it,
`field-language_<version>.zip` contains the plugin DLL, logo, metadata and its MIT license. One managed DLL
supports the target Jellyfin runtime across platforms; no separate Unraid binary is needed.

To publish after sample validation:

1. Push these changes to **your fork**, then enable Actions if GitHub prompts you.
2. Open **Actions → Build and release → Run workflow**, select `main`, and check `publish`.
   Leaving it unchecked builds an artifact without creating a release or editing the catalogue.
3. Alternatively, push a tag matching the project's four-part assembly version, such as
   `v2.5.0.0`. A tag mismatch fails packaging instead of publishing a mislabeled DLL.
4. The workflow publishes the ZIP, MD5/SHA-256 checksums, and a catalogue manifest to
   [Releases](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/releases). It then updates
   `manifest.json` and `CHANGELOG.md` on `main`. Release notes include the hand-written highlights
   and linked commits since the previous reachable, earlier four-part version tag.
5. Add the fork's repository URL from [Install](#install) to Jellyfin, install/update the plugin,
   restart, and follow the sample-first original-title rollout before library-wide approval.

Publishing uses GitHub's built-in `GITHUB_TOKEN`; no personal access token is required. The release
job needs permission to write repository contents and push its catalogue/changelog commit to
`main`. If branch protection prevents that push, the release assets remain published: download
the release's `manifest.json` and merge its new entry (preserving existing versions), and copy its
release notes into `CHANGELOG.md` through a normal PR. Until the catalogue commit lands, Jellyfin
will not see the new version through the repository URL. Ordinary PR/build jobs have read-only
permissions and cannot publish.

For the next version, update `Version`, `AssemblyVersion`, and `FileVersion` in the project,
`version` in `build.yaml`, and add the matching four-part version section to `CHANGELOG.md` before
running the workflow. Existing published archives are never overwritten. Pull the workflow's
catalogue/changelog commit before starting further work.

The release job checks the version, tag, checksums and catalogue before it publishes anything. If it
stops after the release was created, run the workflow again: it takes the published files and only
adds the missing catalogue entry. If it was stopped while uploading, GitHub shows a draft release;
delete the draft first. A version that is already in the catalogue cannot be published
again with different content; raise the version instead.

The build uses exact versions. NuGet packages are recorded in `packages.lock.json`; after changing a
package reference, run `dotnet restore` in both project folders and commit the changed lock files,
because the workflow refuses others. The .NET SDK version is set in `build.yml` and is updated by
hand. GitHub Actions are pinned to commits, and Dependabot proposes updates for them.

Local release-tooling checks and packaging (Python 3.10+; use a fresh output directory):

```bash
python3 -m unittest discover -s tests -p 'test_release.py' -v
python3 scripts/release.py package --output dist \
  --repository idontwantfame/jellyfin-plugin-fieldlang --tag v2.5.0.0 --commit HEAD
```

## Prior art

[Polyglot](https://github.com/Maronato/jellyfin-plugin-polyglot) solves a related problem a
different way: whole mirrored libraries, one per language, via hardlinks. This plugin works at field
level inside a single library.

Long-standing upstream requests for the same thing:
[#10076](https://github.com/jellyfin/jellyfin/issues/10076),
[jellyfin-web#332](https://github.com/jellyfin/jellyfin-web/issues/332),
[#16400](https://github.com/jellyfin/jellyfin/issues/16400).

## AI disclosure

The upstream plugin was written with substantial AI assistance (Claude); this fork's extensions,
review fixes, and release tooling were developed with Codex assistance, as
[Jellyfin's LLM policy](https://jellyfin.org/docs/general/contributing/llm-policies/) asks
third-party projects to state.

It is not untested output. It was verified end to end against a live Jellyfin 10.11.11 library —
699 items swept, titles left in English while descriptions came back in Turkish, and fields with no
data in the target language left alone rather than blanked. The task-versus-provider design came
from reading `MetadataService.ExecuteRemoteProviders` rather than guessing at it.

Bugs are mine. Issues and pull requests welcome.

## License

MIT
