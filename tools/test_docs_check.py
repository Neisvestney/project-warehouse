import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

from docs_check import affected, check


class DocsCheckTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.docs = self.root / "docs"
        self.docs.mkdir()
        self.entry = self.docs / "README.md"
        self.page = self.docs / "док.md"

    def test_links_and_fences(self):
        self.entry.write_text("[go](док.md#тест-1)\n~~~md\n[x](missing)\n~~~", encoding="utf8")
        self.page.write_text("# Тест\n## Тест\n[back](README.md)", encoding="utf8")
        self.assertEqual(check(self.root), ([], 2, 2))

    def test_errors(self):
        self.entry.write_text('\x60<a id="oops">\x60 [go](#oops) [file](missing.md)', encoding="utf8")
        self.page.touch()
        errors, _, _ = check(self.root)
        self.assertEqual(len(errors), 3)
        for reason in ("Unreachable", "missing anchor", "missing target"):
            self.assertTrue(any(reason in error for error in errors))

    def test_source_directory(self):
        self.entry.write_text("[source](../src/?plain=1)", encoding="utf8")
        self.assertEqual(list(affected(self.root, {self.root / "src/example.cs"})), [Path("docs/README.md")])


if __name__ == "__main__":
    unittest.main()
