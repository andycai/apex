"""契约检查器的变异回归；不修改真实 proto。"""
import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path

import check_contract as contract


class ContractShapeTests(unittest.TestCase):
    def fields(self, declaration):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "test.proto"
            path.write_text("message C2G_LoginRequest {\n  " + declaration + "\n}\n")
            return contract.parse_fields(path)

    def test_repeated_is_not_singular(self):
        self.assertNotEqual(self.fields("string account = 1;"),
                            self.fields("repeated string account = 1;"))

    def test_optional_presence_is_not_implicit(self):
        self.assertTrue(self.fields("optional string account = 1;")["C2G_LoginRequest"])
        self.assertNotEqual(self.fields("string account = 1;"),
                            self.fields("optional string account = 1;"))

    def test_qualified_type_is_normalized(self):
        self.assertEqual(self.fields("demo.User user = 1;"),
                         self.fields("User user = 1;"))

    def test_unsupported_map_is_rejected_instead_of_silently_ignored(self):
        with self.assertRaisesRegex(ValueError, "不支持"):
            self.fields("map<string, int32> values = 1;")

    def test_strict_rejects_missing_companion_repository(self):
        with tempfile.TemporaryDirectory() as directory, \
                patch.object(contract, "GAME_PROTO_ROOT", Path(directory)), \
                patch("sys.argv", ["check_contract.py", "--strict"]):
            self.assertEqual(1, contract.main())


if __name__ == "__main__":
    unittest.main()
