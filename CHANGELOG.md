# Changelog

## 2.5.0.0

Behaviour that changes with this version:

- Fields that you locked yourself, or edited after the plugin wrote them, are no longer changed.
  The plugin records its own locks and releases them when the lock is unticked or the rule removed.
  During the first complete run after the update, a lock on exactly the localized text counts as the
  plugin's own.
- The scheduled task fails with a message when TMDb rejects the key or stops answering, instead of
  finishing as if everything were done.
- Seasons and episodes of series with another display order, and files with several episodes, are
  left alone. TMDb's numbers belong to other episodes there.
- TMDb's fallback for untranslated titles, and generic names such as "Episode 5", no longer replace
  a real title. A field without data in the chosen language is no longer locked.
- For an item in several libraries, the first configured library with a rule for a field decides.
  A display title needs the approval of the rule that is used.
- Approving a sample covers the reviewed title only, not a different one that TMDb proposes later.

Corrections:

- Write the configuration to a new file first, keep the previous version, and restore it when the
  file is damaged; display-title rules then need a new approval. Record each title in a small file of
  its own before it is changed.
- Read each item again right before changing it, so that edits, locks, rollbacks and deletions made
  during a run are kept.
- Continue a rollback after an item that cannot be saved, and report restored, skipped and failed
  titles. Allow suspended titles to be managed again.
- Run the preview in the background with progress, so large libraries do not end in a timeout.
- Save settings during a run without waiting for its end. Refuse to replace settings that changed
  since the page was opened, and change only the rules that the page shows.
- Skip titles with characters that cannot be stored in the configuration file.
- Wait when TMDb limits the request rate, and read all episodes of a season with one request.
- Log changes, approvals and rollbacks, with a summary after each run.
- Settings page: hide the key, name every field, and show rows that prevent saving.
- Releases: check everything before publishing, resume an interrupted release, and pin the SDK,
  packages and actions.

<!-- generated-commit-changelog -->

### Commits since v2.4.1.0

- chore: raise the version to 2.5.0.0 ([6e6ba37](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/6e6ba3774ace0b08158455524be646c36a0ca769))
- ci: check releases before publishing and pin the build inputs ([e193599](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/e1935995fa683405f8170f16a4e7a66f2905ead2))
- fix: keep people's edits and locks, and survive interrupted saves ([ef2a0ec](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/ef2a0ec3b13856e0f93ba7216808726b69982e14))
- chore: publish catalogue entry for v2.4.1.0 ([ddce07b](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/ddce07bc7c2d83e11fd573615fe8ed90b428dc5d))

## 2.4.1.0

- Save and preview in one step, then approve and start the scheduled task from the settings page.

- Add a Field Language logo for installed plugins and the catalogue.

- Make display-title controls and safety actions more compact and usable on narrow screens.
- Copy display-title rules between movie and series libraries, including unsaved edits.
  Copies are independent and still require saving and review.

<!-- generated-commit-changelog -->

### Commits since v2.3.0.0

- Simplify title review and apply workflow ([ff05271](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/ff05271ea65930e4f0027676995983b342e6680b))
- Add Field Language plugin artwork ([425b356](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/425b3560b7eaeea1b5e0e99ccb98f87580d8d8f9))
- Improve settings layout and copy display-title rules ([af2a794](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/af2a794b91fe0dcb4297501793938fc20b72dde2))
- chore: publish catalogue entry for v2.3.0.0 ([c966288](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/c966288dfa3f763c14cb31e33d97ebaf9c7af216))

## 2.3.0.0

- Add a generic translated-title action to each source-language rule and the default action.
  Choose any two-letter target language with an optional region, such as en, pl or pt-BR.
- Read explicit translations from TMDb. Missing translations leave the current title alone,
  rather than accepting a provider fallback in a different language. Prefer the chosen region;
  bare English prefers GB then US. Support movie titles and series names.
- Bind approvals to target languages as well as actions. Preserve existing 2.2 approvals when
  no translated-title actions are configured. Reuse title backups, manual-edit protection and rollback.
- Cover native/translated/keep combinations, future imports, regional fallback, missing translations,
  concurrent provider corrections, transient failures, cancellation, XML reloads and target approval changes.

<!-- generated-commit-changelog -->

### Commits since v2.1.0.0

- docs: prepare installation instructions for the 2.3 release ([817f7d2](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/817f7d2cf4529873524209f535b9108576c83ae9))
- build: anonymize source paths in local release assemblies ([b391c94](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/b391c941fd9606cd7f65ffa2a7cf82ca0537da76))
- feat: support generic source-to-target title rules ([e499495](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/e499495d99636d694412cd01b0f69ac2e99b1319))
- feat: add original-language rules for display titles ([3ed5aba](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/3ed5abaa9a25e112f5210b1bd9e04a61075900e1))
- chore: publish catalogue entry for v2.1.0.0 ([f1c1a9e](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/f1c1a9e410ce94ef549a485e2effc005e68c1fcf))

## 2.2.0.0 — Unreleased

- Add display-title language rules to each library's movie/series original-title settings.
  Choose use original title or keep current title per original language, with a configurable
  default for other known languages. New rules start with Polish enabled, Japanese disabled,
  and other languages left alone; existing rules retain their previous behavior.
- Read source language from TMDb rather than audio tracks or library translation settings.
  Unknown languages, missing provider IDs and failed requests keep titles and locks unchanged.
- Bind approvals to normalized language conditions. Changing a condition requires a new
  preview and approval, including for future imports. Preserve the existing title journal,
  manual-edit protections, explicit sorting, and rollback behavior.
- Add regression coverage for conditional previews, excluded sample approvals, new imports,
  repeated sweeps, default actions, duplicate conditions, approval invalidation and XML reloads.

## 2.1.0.0

- Add GitHub build/test artifacts and tag/manual releases, catalogue publication, archive
  checksums, and release changelogs generated from commits since the previous version tag.
- Point installation documentation to idontwantfame's fork and credit rbcetin as the original author.
- Add per-item original titles for movies and series on Jellyfin 12, using populated valid Jellyfin
  original titles and falling back to TMDb original titles through provider IDs.
- Add read-only previews, selected sample application, and explicit approval of libraries and
  future imports before the scheduled task can apply the rule.
- Preserve existing manual locks and later title edits; original titles always use a title lock.
  Respect full metadata locks even when added after initial application, including during rollback.
- Save title backups before writes, recover interrupted applications and rollbacks, preserve
  manual sort-title edits, and revoke rules and approvals during rollback.
- Persist pending backups again before lock-only retries when the first configuration save failed.
- Keep server-owned backups and approvals across unrelated or stale dashboard configuration saves;
  revoke sample approvals when their original-title rules are removed.
- Skip transient TMDb timeouts per item without aborting the sweep; retain actual user cancellation.
- Respect cancelled requests even when TMDb metadata is already cached.
- Keep sweeps running after repository-level timeouts unrelated to task cancellation, retain
  recovery journals for retry, and report completion for empty libraries.
- Snapshot scheduled-task rules under the metadata mutation gate to avoid racing rollback or
  configuration saves; propagate cancellation even when no enabled rules remain.
- Finish remote lookups before editing shared metadata, respect full item locks added during
  lookups, and preserve unrelated field locks added while waiting for TMDb.
- Discard responses when provider identity or original-title source metadata changes during a
  lookup; report the reason in dry-run output and retry against corrected metadata on the next run.
- Recheck title edits and metadata locks after dry-run lookups so concurrently protected items
  are not presented as eligible sample changes.
- Keep interrupted rollback recoverable when an original-title rule is reenabled and reapproved;
  pending recovery is distinct from a manual title override.
- Respect removed title locks during rollback, even before the scheduled task detects the edit;
  retain interrupted-write recovery and backups for deliberately skipped items.
- Accept legitimate titles such as “Unknown” without treating their words as placeholders.
- Fix equal-sized metadata-lock swaps and remove obsolete documentation about an event hook.
- Add regression checks for application, approval, rollback, timeout handling, XML-backed plugin
  restarts, and the release assembly version. Jellyfin 12.1/Neptune live validation remains pending.

This release targets Jellyfin 12.0.0.0 ABI and .NET 10. The published repository manifest remains
unchanged until a release archive and its checksum are available.

<!-- generated-commit-changelog -->

### Commits in this release

- docs: document fork releases and credit the original author ([e071ed3](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/e071ed37bc4ef31994d20634e7a8fdacc4996338))
- ci: build package and publish plugin releases with commit changelogs ([c0dae36](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/c0dae36e08ff1b92ec9e32d712c5b1f28d29f8cb))
- docs: distinguish local original-title installation from published releases ([ec04831](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/ec0483123272c08bab3f6c179aa484489f792d94))
- fix: respect cancellation before serving cached TMDb metadata ([e5242a4](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/e5242a4d20bf0c6ac7e458f68abe9e6976e0d8fa))
- fix: serialize scheduled-task rule snapshots with configuration changes ([a6b53b6](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/a6b53b6025565928d1085f1369ca6f63fb8ea3c5))
- fix: persist recovery journals before lock-only retries ([63ee1a0](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/63ee1a034a5f195c4083f8a39d5cfcb0d7e0b7df))
- fix: revalidate title preservation after dry-run lookups ([7e68e69](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/7e68e69259ca4b52ce615da2bb538d17cc3fe4ef))
- fix: discard TMDb responses after metadata identity changes ([9ab6576](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/9ab65769530ce48ff468f9f63708a73d1600a69f))
- fix: keep metadata sweeps resilient to repository timeouts ([5670b27](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/5670b27be679fbe2fca0e46257cc72b0e7b49a36))
- fix: respect removed title locks during rollback ([ddd66b3](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/ddd66b3709ffae05a9618b359b689d818785e2e8))
- docs: document original-title rollout validation and rollback ([bc7d660](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/bc7d6607ece9d4726d67a3f3b22645e9bca18e0e))
- test: cover original-title approvals recovery and metadata safety ([07662e4](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/07662e450f63142aecb26a3d050681393a1d3fae))
- chore: prepare version 2.1.0 for Jellyfin 12 ([d0785ef](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/d0785efefd795e654fce646df66110505ef17001))
- feat: add reviewed server-stored original titles with recoverable rollback ([a63245f](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/a63245fa84f6b078f044049e50387a458787d71f))
- fix: persist metadata lock changes when the lock count stays equal ([428efef](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/428efef0acbe97b2de62afff208743cb80cb5ef9))
- fix: treat transient TMDb timeouts as retryable lookup failures ([622348c](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/622348c6b46c1136ed0a410f7ab921eff0637187))
- Target Jellyfin 12 (net10.0, ABI 12.0.0.0) as v2.0.0.0 ([84ed6c5](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/84ed6c5ac20bef8c8db6deb0c22131e3e2992dda))
- Disclose AI assistance in the README ([3b7b4c6](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/3b7b4c669302ba2c9f71f3754794f08724e36ded))
- Add plugin repository manifest for v1.0.0.0 ([f3e08cd](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/f3e08cdae9e0b8be2f7f4bf811be0036b8dc375d))
- Trim README, drop CLAUDE.md from the repo ([3bfbbf9](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/3bfbbf91238430ffa55237fd027a93509e39df43))
- Make locking per rule instead of one global toggle ([f6b100a](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/f6b100a79eec9788215fd2d631b950b0fb395a34))
- Collapse libraries into accordions; define each field in one place ([18b7b3f](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/18b7b3f1873937295d9ebee0e3a547ae9688bd54))
- Drop the ItemAdded/ItemUpdated hook; scheduled task is the only mechanism ([766b908](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/766b908a5369086150b385f275ed75c2988294fe))
- Config page: link TMDb signup and API settings from the key field ([e107fcc](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/e107fcc1125a8ff2cd5649014b67eeac0fc0a21e))
- Field Language: per-field metadata language plugin for Jellyfin ([5b2e7d1](https://github.com/idontwantfame/jellyfin-plugin-fieldlang/commit/5b2e7d19be9aae7513a47536e11d50f33a6afe3e))
