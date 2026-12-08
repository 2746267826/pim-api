from copy import deepcopy
import json
from pathlib import Path
import unittest

from openapi_modules import (
    ContractError, SHARED, affected, module_bundle, definitions, load, module_file,
    operations, require_equal, restore, split,
)


ROOT = Path(__file__).resolve().parents[2]
LAYOUT = load(ROOT / "contract/routing.json")
SAMPLE_MODULES = ("calendar", "pc", "mobile", "files", "native-notes")


class ModuleContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        aggregate = ROOT / "contract/openapi.json"
        if aggregate.is_file():
            cls.original = load(aggregate)
        else:
            from openapi_modules import read_documents
            cls.original = restore(LAYOUT, read_documents(ROOT / "contract", LAYOUT))
        cls.docs = split(cls.original, LAYOUT)

    def test_round_trip_and_bundles(self):
        aggregate = restore(LAYOUT, self.docs)
        require_equal(self.original, aggregate)
        self.assertEqual(7, len(operations(self.docs["fallback.json"])))
        for name in LAYOUT["modules"]:
            file = module_file(name)
            packaged = module_bundle(aggregate, LAYOUT, name)
            self.assertEqual(operations(self.docs[file]), operations(packaged))
            self.assertNotIn("../shared.json#", json.dumps(packaged))
            self.assertNotIn("/api/{path}", packaged["paths"])

    def test_five_independent_changes_compose_in_either_order(self):
        changes = {}
        for name in SAMPLE_MODULES:
            source = deepcopy(self.original)
            method, path = sorted(operations(self.docs[module_file(name)]))[0]
            source["paths"][path][method]["summary"] = f"Test update for {name}"
            changed = split(source, LAYOUT, self.docs[SHARED])
            self.assertEqual([module_file(name)], [file for file in changed if changed[file] != self.docs[file]])
            self.assertEqual([name], affected(self.docs, changed, LAYOUT))
            changes[name] = changed[module_file(name)]
        for order in (SAMPLE_MODULES, reversed(SAMPLE_MODULES)):
            composed = dict(self.docs)
            for name in order:
                composed[module_file(name)] = changes[name]
            aggregate = restore(LAYOUT, composed)
            self.assertEqual(operations(self.original), operations(aggregate))
            for name in SAMPLE_MODULES:
                method, path = sorted(operations(self.docs[module_file(name)]))[0]
                self.assertEqual(f"Test update for {name}", aggregate["paths"][path][method]["summary"])

    def test_shared_impact_and_single_definition(self):
        changed = deepcopy(self.docs)
        altered = changed[SHARED]["components"]["schemas"]["StringApiResponse"]
        altered["description"] = "Changed shared envelope"
        self.assertEqual(sorted(LAYOUT["modules"]), sorted(affected(self.docs, changed, LAYOUT)))
        self.assertEqual(1, sum(("schemas", "StringApiResponse") in definitions(document)
                                for document in self.docs.values()))
        changed[module_file("calendar")]["components"]["schemas"]["StringApiResponse"] = altered
        with self.assertRaisesRegex(ContractError, "cannot redefine shared component"):
            restore(LAYOUT, changed)

    def test_rejects_unknown_routes_and_dangling_refs(self):
        unowned = deepcopy(self.original)
        unowned["paths"]["/api/v1/unknown-segment/item"] = {}
        with self.assertRaisesRegex(ContractError, "exactly one module owner"):
            split(unowned, LAYOUT)
        broken = deepcopy(self.docs)
        del broken[SHARED]["components"]["schemas"]["StringApiResponse"]
        with self.assertRaisesRegex(ContractError, "dangling"):
            restore(LAYOUT, broken)


if __name__ == "__main__":
    unittest.main()
