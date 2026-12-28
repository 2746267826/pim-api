import unittest

from verify_client_compat import Compatibility


def document(response, request):
    return {"paths": {"/example": {"post": {
        "requestBody": {"content": {"application/json": {"schema": request}}},
        "responses": {"200": {"content": {"application/json": {"schema": response}}}},
    }}}}


def obj(fields, required):
    return {"type": "object", "properties": {key: {"type": "string"} for key in fields},
            "required": required}


class ClientCompatibilityTests(unittest.TestCase):
    def test_old_reader_may_ignore_a_new_required_response_field(self):
        old = document(obj(["id"], ["id"]), obj(["id"], ["id"]))
        new = document(obj(["id", "phase"], ["id", "phase"]), obj(["id"], ["id"]))
        open_reader = Compatibility(old, new, True)
        closed_reader = Compatibility(old, new, False)
        entry = {"path": "/example", "method": "POST"}
        open_reader.compare(entry)
        closed_reader.compare(entry)
        self.assertEqual([], open_reader.problems)
        self.assertTrue(closed_reader.problems)

    def test_approved_response_field_removal_is_limited_to_named_fields(self):
        old = document(obj(["id", "shellVersion", "unexpected"], ["id"]), obj(["id"], ["id"]))
        new = document(obj(["id"], ["id"]), obj(["id"], ["id"]))
        check = Compatibility(
            old, new, True,
            {("get", "/example"): {"shellVersion"}},
        )
        check.compare({"path": "/example", "method": "GET"})
        expected = ["GET /example response 200 application/json: fields removed ['unexpected']"]
        self.assertEqual(expected, check.problems)

    def test_approved_response_field_removal_does_not_cover_other_operations(self):
        old = document(obj(["id", "shellVersion"], ["id"]), obj(["id"], ["id"]))
        new = document(obj(["id"], ["id"]), obj(["id"], ["id"]))
        check = Compatibility(
            old, new, True,
            {("get", "/another-operation"): {"shellVersion"}},
        )
        check.compare({"path": "/example", "method": "GET"})
        self.assertTrue(any("fields removed ['shellVersion']" in problem for problem in check.problems))

    def test_omitted_response_field_or_required_request_field_fails(self):
        old = document(obj(["id"], ["id"]), obj(["id"], ["id"]))
        new = document(obj([], []), obj(["id", "phase"], ["id", "phase"]))
        check = Compatibility(old, new, True)
        check.compare({"path": "/example", "method": "POST"})
        self.assertTrue(any("new required fields" in problem for problem in check.problems))
        self.assertTrue(any("required fields may disappear" in problem for problem in check.problems))


if __name__ == "__main__":
    unittest.main()
