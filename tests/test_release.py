import copy
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
import zipfile

from scripts.release import check_publication, commit_notes, merge_manifest, package, published_changelog


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="fieldlang-release-tests-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        source = Path(__file__).resolve().parents[1]
        self.project = self.root / "Jellyfin.Plugin.FieldLang"
        self.project.mkdir()
        for name in ("Jellyfin.Plugin.FieldLang.csproj", "build.yaml", "logo.png"):
            shutil.copyfile(source / "Jellyfin.Plugin.FieldLang" / name, self.project / name)
        for name in ("manifest.json", "CHANGELOG.md", "LICENSE"):
            shutil.copyfile(source / name, self.root / name)
        self.version = ET.parse(
            self.project / "Jellyfin.Plugin.FieldLang.csproj").findtext("PropertyGroup/AssemblyVersion")
        # Published current versions must not make future source-tree fixtures depend on an
        # actual built DLL's checksum. Every test starts with older catalogue entries only.
        manifest_path = self.root / "manifest.json"
        manifest = json.loads(manifest_path.read_text())
        manifest[0]["versions"] = [entry for entry in manifest[0]["versions"] if entry["version"] != self.version]
        manifest_path.write_text(json.dumps(manifest))
        self.dll = self.project / "bin/Release/net10.0/Jellyfin.Plugin.FieldLang.dll"
        self.dll.parent.mkdir(parents=True)
        self.dll.write_bytes(b"test plugin binary")
        self.repository = "idontwantfame/jellyfin-plugin-fieldlang"

    def packaged(self, folder="dist"):
        output = self.root / folder
        package(self.root, output, self.repository, "v" + self.version)
        return output, json.loads((output / "manifest.json").read_text())

    def test_archive_and_catalogue(self):
        output, manifest = self.packaged()
        archive = output / f"field-language_{self.version}.zip"
        with zipfile.ZipFile(archive) as bundle:
            self.assertEqual(bundle.namelist(), [self.dll.name, "LICENSE", "logo.png", "meta.json"])
            self.assertEqual(bundle.read(self.dll.name), self.dll.read_bytes())
            self.assertIn(b"rbcetin", bundle.read("LICENSE"))
            self.assertEqual(bundle.read("logo.png"), (self.project / "logo.png").read_bytes())
            self.assertEqual(json.loads(bundle.read("meta.json"))["imagePath"], "logo.png")
        entry = manifest[0]["versions"][0]
        self.assertEqual(entry["version"], self.version)
        self.assertEqual(entry["checksum"], hashlib.md5(archive.read_bytes(), usedforsecurity=False).hexdigest())
        self.assertIn(f"/{self.repository}/releases/download/v{self.version}/", entry["sourceUrl"])
        self.assertEqual(manifest[0]["owner"], "idontwantfame")
        previous = json.loads((self.root / "manifest.json").read_text())
        self.assertEqual(manifest[0]["versions"][1:], previous[0]["versions"])
        self.assertIn(hashlib.sha256(archive.read_bytes()).hexdigest(), (output / (archive.name + ".sha256")).read_text())

    def test_archive_is_repeatable(self):
        first, _ = self.packaged("first")
        second, _ = self.packaged("second")
        name = f"field-language_{self.version}.zip"
        self.assertEqual((first / name).read_bytes(), (second / name).read_bytes())

    def test_ci_can_package_a_changed_current_version_without_changing_catalogue(self):
        _, published = self.packaged("published")
        path = self.root / "manifest.json"
        path.write_text(json.dumps(published))
        self.dll.write_bytes(b"changed development binary")
        _, candidate = self.packaged("development")
        self.assertEqual(json.loads(path.read_text()), published)
        self.assertNotEqual(candidate[0]["versions"][0]["checksum"], published[0]["versions"][0]["checksum"])
        with self.assertRaises(ValueError):
            merge_manifest(published, candidate)

    def test_wrong_tag_is_rejected_without_output(self):
        with self.assertRaises(ValueError):
            package(self.root, self.root / "dist", self.repository, "v999.0.0.0")
        self.assertFalse((self.root / "dist").exists())

    def test_version_mismatch_is_rejected(self):
        path = self.project / "build.yaml"
        path.write_text(path.read_text().replace(f'version: "{self.version}"', 'version: "999.0.0.0"'))
        with self.assertRaises(ValueError):
            self.packaged()

    def test_host_abi_mismatch_is_rejected(self):
        path = self.project / "build.yaml"
        path.write_text(path.read_text().replace('targetAbi: "12.0.0.0"', 'targetAbi: "13.0.0.0"'))
        with self.assertRaises(ValueError):
            self.packaged()

    def test_missing_build_is_rejected_before_output(self):
        self.dll.unlink()
        with self.assertRaises(FileNotFoundError):
            self.packaged()
        self.assertFalse((self.root / "dist").exists())

    def test_existing_output_is_not_overwritten(self):
        output, _ = self.packaged()
        before = (output / "metadata.json").read_bytes()
        with self.assertRaises(FileExistsError):
            self.packaged()
        self.assertEqual((output / "metadata.json").read_bytes(), before)

    def test_merge_is_idempotent(self):
        _, manifest = self.packaged()
        self.assertEqual(merge_manifest(manifest, manifest), manifest)

    def test_merge_preserves_newer_and_upstream_entries(self):
        _, released = self.packaged()
        current = json.loads((self.root / "manifest.json").read_text())
        newer = copy.deepcopy(released[0]["versions"][0])
        newer["version"] = "99.0.0.0"
        current[0]["versions"].insert(0, newer)
        merged = merge_manifest(current, released)
        self.assertEqual(merged[0]["versions"][0], newer)
        self.assertEqual(merged[0]["versions"][1], released[0]["versions"][0])
        self.assertEqual(merged[0]["versions"][2:], current[0]["versions"][1:])

    def test_changed_published_archive_is_rejected(self):
        _, released = self.packaged()
        changed = copy.deepcopy(released)
        changed[0]["versions"][0]["checksum"] = "0" * 32
        with self.assertRaises(ValueError):
            merge_manifest(released, changed)

    def test_different_plugin_is_rejected(self):
        _, released = self.packaged()
        changed = copy.deepcopy(released)
        changed[0]["guid"] = "another-plugin"
        with self.assertRaises(ValueError):
            merge_manifest(released, changed)

    def test_published_changelog_replaces_only_its_section(self):
        original = "# Changelog\n\n## 3.0.0.0 — Unreleased\n\nFuture\n\n## 2.1.0.0 — Unreleased\n\nDraft\n\n## 2.0.0.0\n\nOld\n"
        updated = published_changelog(original, "2.1.0.0", "Highlights\n\n### Commits\n\n- Fixed")
        self.assertIn("3.0.0.0 — Unreleased\n\nFuture", updated)
        self.assertNotIn("2.1.0.0 — Unreleased", updated)
        self.assertIn("## 2.1.0.0\n\nHighlights", updated)
        self.assertIn("2.0.0.0\n\nOld", updated)
        self.assertEqual(published_changelog(updated, "2.1.0.0", "Highlights\n\n### Commits\n\n- Fixed"), updated)

    def test_commit_notes_use_the_previous_release_tag(self):
        def git(*args):
            # Without the developer's own settings, which may require signed commits and tags.
            environment = {**os.environ, "GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_SYSTEM": os.devnull}
            return subprocess.check_output(
                ["git", "-C", str(self.root), "-c", "user.name=Test", "-c", "user.email=test@example.invalid", *args],
                text=True, env=environment).strip()
        git("init", "-q")
        git("add", ".")
        git("commit", "-qm", "Old upstream work")
        git("tag", "v2.0.0.0")
        (self.root / "work.txt").write_text("new work")
        git("add", "work.txt")
        git("commit", "-qm", "fix: preserve [manual] titles")
        commit = git("rev-parse", "HEAD")
        git("tag", "v" + self.version)
        notes = commit_notes(self.root, self.repository, self.version, commit)
        self.assertIn("Commits since v2.0.0.0", notes)
        self.assertIn(r"preserve \[manual\] titles", notes)
        self.assertIn(f"https://github.com/{self.repository}/commit/{commit}", notes)
        self.assertNotIn("Old upstream work", notes)
        changelog_path = self.root / "CHANGELOG.md"
        changelog_path.write_text(changelog_path.read_text() + "\n\n" + notes + "\n")
        package(self.root, self.root / "with-notes", self.repository, "v" + self.version, commit)
        rendered = (self.root / "with-notes/release-notes.md").read_text()
        self.assertEqual(rendered.count("<!-- generated-commit-changelog -->"), 1)
        self.assertEqual(rendered.count(f"/commit/{commit}"), 1)

    def catalogue(self):
        return json.loads((self.root / "manifest.json").read_text())

    def interrupted_release(self):
        """A published release and a later build of the same version."""
        published, manifest = self.packaged("published")
        self.dll.write_bytes(b"built from a later commit")
        later, _ = self.packaged("later")
        return published, manifest, later

    def test_a_new_version_can_be_published(self):
        output, _ = self.packaged()
        self.assertTrue(check_publication(output, self.catalogue(), "commit"))
        self.assertTrue(check_publication(output, self.catalogue(), "commit", tag_commit="commit"))

    def test_a_tag_on_another_commit_stops_the_release(self):
        output, _ = self.packaged()
        with self.assertRaisesRegex(ValueError, "belongs to commit other"):
            check_publication(output, self.catalogue(), "commit", tag_commit="other")

    def test_different_files_for_a_catalogued_version_are_rejected_before_publishing(self):
        _, manifest, later = self.interrupted_release()
        with self.assertRaisesRegex(ValueError, "Refusing to replace"):
            check_publication(later, manifest, "commit")

    def test_an_interrupted_release_is_resumed_with_its_own_files(self):
        published, _, later = self.interrupted_release()
        self.assertFalse(check_publication(later, self.catalogue(), "later", published, "earlier"))

    def test_an_existing_release_must_describe_this_version(self):
        published, _, later = self.interrupted_release()
        original = json.loads((published / "manifest.json").read_text())
        for field, value in (("version", "99.0.0.0"), ("targetAbi", "99.0.0.0"),
                             ("sourceUrl", "https://example.invalid/other.zip"), ("owner", "somebody else")):
            changed = copy.deepcopy(original)
            (changed[0] if field == "owner" else changed[0]["versions"][0])[field] = value
            (published / "manifest.json").write_text(json.dumps(changed))
            with self.subTest(field), self.assertRaisesRegex(ValueError, f"another {field}"):
                check_publication(later, self.catalogue(), "later", published, "earlier")

    def test_a_finished_release_can_be_repeated_but_not_changed(self):
        published, manifest, later = self.interrupted_release()
        self.assertFalse(check_publication(published, manifest, "commit", published, "commit"))
        with self.assertRaisesRegex(ValueError, "raise the version"):
            check_publication(later, manifest, "later", published, "earlier")

    def test_an_incomplete_or_damaged_release_is_rejected(self):
        published, _, later = self.interrupted_release()
        archive = f"field-language_{self.version}.zip"
        for name in (archive, archive + ".md5", archive + ".sha256", "manifest.json"):
            content = (published / name).read_bytes()
            with self.subTest("missing", name=name):
                (published / name).unlink()
                with self.assertRaisesRegex(ValueError, "missing: " + re.escape(name)):
                    check_publication(later, self.catalogue(), "commit", published)
            (published / name).write_bytes(content)
        (published / archive).write_bytes(b"something else")
        with self.assertRaisesRegex(ValueError, "checksum does not match"):
            check_publication(later, self.catalogue(), "commit", published)


class WorkflowTests(unittest.TestCase):
    """The workflow can only run on GitHub, so these tests hold on to its decisive lines."""

    def setUp(self):
        self.workflow = (Path(__file__).resolve().parents[1] / ".github/workflows/build.yml").read_text()

    def test_actions_are_pinned_to_commits(self):
        actions = re.findall(r"uses: *(\S+)", self.workflow)
        self.assertGreater(len(actions), 0)
        for action in actions:
            self.assertRegex(action, r"^[\w.-]+/[\w.-]+@[0-9a-f]{40}$")

    def test_a_push_does_not_share_the_group_of_a_manual_release(self):
        group = re.search(r"^concurrency:\n(?:  #.*\n)*  group: (.*)$", self.workflow, re.MULTILINE).group(1)
        self.assertIn("github.event_name", group)

    def test_the_tag_of_an_existing_release_must_belong_to_main(self):
        self.assertIn('git merge-base --is-ancestor "$tag_commit" HEAD', self.workflow)

    def test_publishing_waits_for_the_check(self):
        steps = re.findall(r"^      - name: (.*)$", self.workflow, re.MULTILINE)
        self.assertLess(steps.index("Check the release before publishing"), steps.index("Publish release assets"))
        self.assertEqual(self.workflow.count("gh release create"), 1)


if __name__ == "__main__":
    unittest.main()
