import importlib.util
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch


SCRIPT = Path(__file__).with_name("build-probe-archive.py")
SPEC = importlib.util.spec_from_file_location("build_probe_archive", SCRIPT)
archive = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(archive)


class CompatibilityReportIngestionTests(unittest.TestCase):
    def test_asix_usb_adapter_has_a_known_vendor(self):
        self.assertEqual("ASIX", archive.vendor_of(
            "ASIX AX88179 USB 3.0 to Gigabit Ethernet Adapter", "USB\\VID_0B95&PID_1790"))

    def test_pci_network_vendors_are_detected_without_a_brand_in_the_description(self):
        for component_id, vendor in (
            (r"PCI\VEN_14E4&DEV_165F", "Broadcom"),
            (r"PCI\VEN_1D6A&DEV_07B1", "Marvell"),
            (r"PCI\VEN_11AB&DEV_4364", "Marvell"),
            (r"PCI\VEN_168C&DEV_003E", "Qualcomm-Atheros"),
        ):
            with self.subTest(component_id=component_id):
                self.assertEqual(vendor, archive.vendor_of("PCIe Network Controller", component_id))

    def test_collector_import_persists_only_anonymized_input_and_regenerates(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / "incoming"
            source.mkdir()
            original = source / "SockTuner-compatibility-host-name.json"
            original.write_text(json.dumps({
                "schemaVersion": 1, "toolVersion": "collector-script-1.0",
                "system": {"operatingSystem": "Windows", "version": "10.0.26300", "machineName": "PRIVATE"},
                "adapters": [{
                    "id": "PRIVATE", "name": "PRIVATE", "description": "Intel test adapter",
                    "interfaceType": "Ethernet", "driver": {"version": "1.0", "infPath": "PRIVATE"},
                    "capabilities": [{
                        "adapterId": "PRIVATE", "adapterName": "PRIVATE", "interfaceDescription": "PRIVATE",
                        "keyword": "NetworkAddress", "displayName": "Network Address", "currentValue": "PRIVATE",
                        "defaultValue": "PRIVATE", "choices": [{"registryValue": "PRIVATE", "displayValue": "PRIVATE"}],
                        "minimum": None, "maximum": None, "step": None, "registryDataType": 1, "canRemove": True,
                    }],
                }],
            }), encoding="utf-8")
            destination = root / "archive"
            reports = destination / "reports"
            with patch.multiple(archive, ARCHIVE=str(destination), REPORTS=str(reports)):
                archive.build([str(source)], write=False)
                self.assertFalse(destination.exists())
                destination.mkdir()
                (destination / "reviewed.json").write_text(json.dumps({
                    "archiveKey": "reviewed", "isVirtual": False,
                    "capabilities": [{"keyword": "NetworkAddress", "tradeOff": "Reviewed setting"}],
                }), encoding="utf-8")
                preview = archive.build([str(source)], write=False)
                self.assertEqual("Reviewed setting", next(iter(preview.values()))["capabilities"][0]["tradeOff"])
                self.assertEqual(preview, archive.build([str(source)]))
                self.assertEqual(preview, archive.build([], write=False))

            archived, = reports.glob("*.json")
            self.assertTrue(archived.name.startswith("SockTuner-compatibility-collector-"))
            contents = archived.read_text(encoding="utf-8")
            self.assertEqual(archived.name, archive.report_archive_name(archived, json.loads(contents)))
            self.assertNotIn("Reviewed setting", contents)
            self.assertNotIn("PRIVATE", contents)
            self.assertNotIn("PRIVATE", json.dumps(preview))
            self.assertIn("PRIVATE", original.read_text(encoding="utf-8"))

    def test_same_default_filename_from_two_sources_gets_distinct_stable_archive_names(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            archive.ARCHIVE = str(root / "archive")
            archive.REPORTS = str(root / "archive" / "reports")
            Path(archive.REPORTS).mkdir(parents=True)
            sources = [root / "one", root / "two"]
            for index, source in enumerate(sources):
                source.mkdir()
                (source / "SockTuner-compatibility.json").write_text(
                    json.dumps({"reportType": "socktuner.compatibility", "variant": index}),
                    encoding="utf-8")

            loaded = archive.load_reports([str(source) for source in sources])
            names = [name for path, name, _ in loaded if os.path.dirname(path) in map(str, sources)]

            self.assertEqual(2, len(set(names)))
            self.assertTrue(all(name.startswith("SockTuner-compatibility-") for name in names))
            path, name, report = loaded[0]
            self.assertEqual(name, archive.report_archive_name(name, report))


if __name__ == "__main__":
    unittest.main()
