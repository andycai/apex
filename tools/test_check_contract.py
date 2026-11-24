"""契约检查器的变异回归；不修改真实 proto / 号表。"""
import json
import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path

import check_contract as contract


BASE_SPEC = {
    "contract_version": 1,
    "constants_namespace": "NexTs.Demo",
    "ranges": {"Login": [11000, 11999], "Demo": [18000, 18999]},
    "ids": {"C2G_LoginRequest": 11001, "G2C_LoginResponse": 11002},
    "kinds": {
        "C2G_LoginRequest": {"kind": "rpc_req", "resp": "G2C_LoginResponse"},
        "G2C_LoginResponse": {"kind": "rpc_resp"},
    },
    "extra": [],
}

BASE_PROTO = """syntax = "proto3";
option csharp_namespace = "NexTs.Demo.Proto";

message C2G_LoginRequest { string account = 1; }
message G2C_LoginResponse { int32 code = 1; }
"""


class Harness:
    """把一份号表与一份 proto 落到临时目录，返回 validate 的结果。"""

    def __init__(self, spec: dict | None = None, proto: str = BASE_PROTO):
        self.spec = json.loads(json.dumps(spec if spec is not None else BASE_SPEC))
        self.proto = proto

    def run(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            spec_path = root / "msg_id.json"
            proto_path = root / "messages.proto"
            spec_path.write_text(json.dumps(self.spec), encoding="utf-8")
            proto_path.write_text(self.proto, encoding="utf-8")
            # 指向不存在的目录：跨仓比对走 skip，变异点只落在本仓规则上。
            with patch.object(contract, "GAME_PROTO_ROOT", root / "no-game-repo"):
                return contract.validate(spec_path, proto_path)


class ShapeRuleTests(unittest.TestCase):
    def errors(self, **overrides) -> list[str]:
        harness = Harness(**overrides)
        return harness.run()[1]

    def test_baseline_is_clean(self):
        self.assertEqual([], self.errors())

    def test_id_outside_every_range_is_rejected(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["ids"]["C2G_LoginRequest"] = 5000
        errors = self.errors(spec=spec)
        self.assertTrue(any("不在任何号段内" in e for e in errors), errors)

    def test_overlapping_ranges_are_rejected(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["ranges"]["Other"] = [11500, 12000]
        errors = self.errors(spec=spec)
        self.assertTrue(any("号段重叠" in e for e in errors), errors)

    def test_missing_kind_is_rejected(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        del spec["kinds"]["G2C_LoginResponse"]
        errors = self.errors(spec=spec)
        self.assertTrue(any("缺 kinds 声明" in e for e in errors), errors)

    def test_rpc_req_must_point_at_rpc_resp(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["kinds"]["C2G_LoginRequest"]["resp"] = "C2G_LoginRequest"
        errors = self.errors(spec=spec)
        self.assertTrue(any("不是 rpc_resp" in e for e in errors), errors)

    def test_duplicate_id_is_rejected(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["ids"]["G2C_LoginResponse"] = 11001
        errors = self.errors(spec=spec)
        self.assertTrue(any("重复" in e for e in errors), errors)

    def test_proto_message_without_id_is_rejected(self):
        proto = BASE_PROTO + "message Orphan { int32 x = 1; }\n"
        errors = self.errors(proto=proto)
        self.assertTrue(any("Orphan" in e and "没分配编号" in e for e in errors), errors)

    def test_id_without_proto_message_needs_extra(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["ids"]["HotPing"] = 19001
        spec["kinds"]["HotPing"] = {"kind": "push"}
        spec["ranges"]["Hot"] = [19000, 19999]
        errors = self.errors(spec=spec)
        self.assertTrue(any("HotPing" in e and "不在 extra 里" in e for e in errors), errors)

        spec["extra"] = ["HotPing"]
        self.assertEqual([], self.errors(spec=spec))

    def test_extra_naming_an_unknown_id_is_rejected(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["extra"] = ["NotInIds"]
        errors = self.errors(spec=spec)
        self.assertTrue(any("NotInIds" in e for e in errors), errors)

    def test_nested_message_may_be_listed_as_dto(self):
        """内嵌结构不单独发包，但生成器看不到「谁引用了谁」：没这份清单就只能全报错。"""
        proto = BASE_PROTO + "message Slot { int32 index = 1; }\n"
        self.assertTrue(any("Slot" in e for e in self.errors(proto=proto)))

        spec = json.loads(json.dumps(BASE_SPEC))
        spec["dto"] = ["Slot"]
        self.assertEqual([], self.errors(spec=spec, proto=proto))

    def test_dto_with_id_is_rejected(self):
        """有编号就会被路由，同时又声称只是内嵌结构，两种说法只能对一种。"""
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["dto"] = ["G2C_LoginResponse"]
        errors = self.errors(spec=spec)
        self.assertTrue(any("同时在 ids 与 dto" in e for e in errors), errors)

    def test_dto_naming_an_unknown_message_is_rejected(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["dto"] = ["NoSuchMessage"]
        errors = self.errors(spec=spec)
        self.assertTrue(any("NoSuchMessage" in e and "dto" in e for e in errors), errors)

    def test_namespace_in_table_is_rejected(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["csharp_namespace"] = "NexTs.Demo.Proto"
        errors = self.errors(spec=spec)
        self.assertTrue(any("不该写 csharp_namespace" in e for e in errors), errors)

    def test_missing_namespace_in_proto_is_rejected(self):
        proto = BASE_PROTO.replace('option csharp_namespace = "NexTs.Demo.Proto";', "")
        errors = self.errors(proto=proto)
        self.assertTrue(any("csharp_namespace" in e for e in errors), errors)

    def test_resp_on_non_request_is_rejected(self):
        spec = json.loads(json.dumps(BASE_SPEC))
        spec["kinds"]["G2C_LoginResponse"]["resp"] = "G2C_LoginResponse"
        errors = self.errors(spec=spec)
        self.assertTrue(any("只有 rpc_req 能声明 resp" in e for e in errors), errors)


class FieldShapeTests(unittest.TestCase):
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


class CrossRepoSkipTests(unittest.TestCase):
    def test_strict_rejects_missing_companion_repository(self):
        with tempfile.TemporaryDirectory() as directory, \
                patch.object(contract, "GAME_PROTO_ROOT", Path(directory)), \
                patch("sys.argv", ["check_contract.py", "--strict"]):
            self.assertEqual(1, contract.main())


if __name__ == "__main__":
    unittest.main()
