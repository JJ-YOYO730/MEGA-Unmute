"""Local-only synthetic 0.32 to 0.31 to 0.32 settings round trips."""
import json
from pathlib import Path
import runpy
import tempfile
import unittest

helpers = runpy.run_path(str(Path(__file__).with_name("preserve-downgrade-options.py")))
keep_options = helpers["keep_options"]


class SettingsTest(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory(prefix="unmute-updater-")
        self.addCleanup(self.folder.cleanup)
        self.root = Path(self.folder.name)
        self.current = self.root/"settings.json"
        self.credential = self.root/"text-credential.dpapi"
        self.before = {"MinutesGlossary": "[6102] PAB=原词\nECU=电控单元", "EnableLongMeetingSplit": True,
                       "TextBackupModel": "backup", "TextApiModel": "primary", "InputDirectories": ["initial"],
                       "TextApiBaseUrl": "https://example.invalid"}
        self.after = {"TextApiModel": "primary", "InputDirectories": ["changed"], "Hotwords": ["变更词"],
                      "TextApiBaseUrl": "https://example.invalid"}
        self.initial = json.dumps(self.before, ensure_ascii=False).encode("utf-8-sig")
        self.current.write_bytes(self.initial)
        self.credential.write_bytes(b"fake opaque envelope")

    def save(self):
        self.assertEqual("snapshot-saved", keep_options(self.root, rollback=True))
        self.assertEqual(self.initial, self.current.read_bytes())

    def test_initial_upgrade_is_byte_stable(self):
        self.assertEqual("no-previous-downgrade", keep_options(self.root, rollback=False))
        self.assertEqual(self.initial, self.current.read_bytes())
        self.assertFalse((self.root / "settings-backups").exists())

    def test_no_change_does_not_serialize_or_migrate(self):
        self.save()
        self.assertEqual("already-preserved", keep_options(self.root, rollback=False))
        self.assertEqual(self.initial, self.current.read_bytes())

    def test_old_editor_changes_survive_and_same_provider_fields_return(self):
        self.save()
        self.current.write_text(json.dumps(self.after), encoding="utf-8-sig")
        self.assertEqual("options-restored", keep_options(self.root, rollback=False))
        actual = json.loads(self.current.read_bytes())
        self.assertEqual({**self.before, **self.after}, actual)
        self.assertEqual("already-preserved", keep_options(self.root, rollback=False))

    def test_do_not_override_a_present_setting(self):
        self.save()
        self.current.write_text(json.dumps({**self.after, "MinutesGlossary": "X", "EnableLongMeetingSplit": False}))
        self.assertEqual("options-restored", keep_options(self.root, rollback=False))
        current = json.loads(self.current.read_bytes())
        self.assertEqual("X", current["MinutesGlossary"])
        self.assertFalse(current["EnableLongMeetingSplit"])

    def test_service_changes_preserve_snapshot_without_reenabling_paid_steps(self):
        self.save()
        for name in ("TextApiModel", "TextApiBaseUrl", "credential"):
            with self.subTest(name=name):
                old = self.after.copy()
                if name == "credential":
                    self.credential.write_bytes(b"changed opaque envelope")
                else:
                    old[name] = "changed"
                raw = json.dumps(old).encode()
                self.current.write_bytes(raw)
                self.assertEqual("service-changed", keep_options(self.root, rollback=False))
                self.assertEqual(raw, self.current.read_bytes())
                self.assertTrue(any(f.read_bytes() == self.initial for f in (self.root/"settings-backups").glob("*.json")))

    def test_damaged_staged_settings_are_not_applied(self):
        self.save()
        folder = self.root / "settings-backups"
        name = json.loads((folder / "unmute-032-downgrade.json").read_bytes())["snapshot"]
        (folder / name).write_bytes(b"{}")
        raw = json.dumps(self.after).encode()
        self.current.write_bytes(raw)
        with self.assertRaises(ValueError):
            keep_options(self.root, rollback=False)
        self.assertEqual(raw, self.current.read_bytes())


if __name__ == "__main__":
    unittest.main()
