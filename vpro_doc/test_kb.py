import sqlite3
import tempfile
import unittest
from contextlib import closing
from pathlib import Path

from build_kb_all import build_index


def page(kind, help_id, body, version="9.6"):
    return f"""<html><head><title>Sample</title>
        <meta name="Microsoft.Help.ContentType" content="{kind}" />
        <meta name="Microsoft.Help.Id" content="{help_id}" /></head>
        <body><table class="TitleTable"><tr><td class="OH_tdTitleColumn">Sample</td>
        <td class="OH_tdRunningTitleColumn">Cognex VisionPro {version}</td></tr></table>
        <div id="mainBody">{body}</div></body></html>"""


class KnowledgeBaseTest(unittest.TestCase):
    def test_mixed_help_directory_preserves_sections_and_overloads(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            docs = root / "html"
            docs.mkdir()
            (root / "help.hhc").write_text(
                '<UL><param name="Name" value="Search"><UL><param name="Name" value="Inspection">'
                '<param name="Local" value="html/guide.htm"></UL></UL>', encoding="utf-8")
            (root / "help.hhk").write_text(
                '<UL><param name="Name" value="Find method"><param name="Local" value="html/api0.htm"></UL>',
                encoding="utf-8")
            (docs / "guide.htm").write_text(page("Concepts", "guide",
                '<a id="limits"></a><div><div class="OH_regiontitle">Limits</div></div>'
                '<p>Image processing in selected space.</p>'), encoding="utf-8")
            for index, signature in enumerate(["", "(System.Boolean)"]):
                (docs / f"api{index}.htm").write_text(page("Reference", "M:Example.Detector.Find" + signature,
                    '<div class="summary">Find candidates.</div>'
                    '<div id="parameters"><dl><dt>filtered</dt><dd>Use filters</dd></dl></div>'
                    '<div class="OH_CollapsibleAreaRegion"><div class="OH_regiontitle">Remarks</div></div>'
                    '<p>Inclusive limit.</p>'), encoding="utf-8")
            db = root / "index.db"
            build_index(db, [(root, None)])
            with closing(sqlite3.connect(db)) as conn:
                self.assertEqual(conn.execute("SELECT value FROM kb_meta WHERE key='documentation_version'").fetchone(), ("9.6",))
                guide = conn.execute("SELECT breadcrumbs, anchor, content FROM chunks WHERE doc_type='walkthrough'").fetchone()
                self.assertEqual(guide[:2], ("Search", "limits"))
                self.assertIn("Image processing in selected space.", guide[2])
                self.assertEqual(conn.execute("SELECT count(*) FROM api_symbols WHERE symbol='Detector.Find'").fetchone(), (2,))
                self.assertEqual(conn.execute("SELECT count(*) FROM api_symbols WHERE symbol='Find'").fetchone(), (1,))
                exact = conn.execute("""SELECT content FROM api_symbols JOIN chunks ON id=chunk_id
                    WHERE symbol='M:Example.Detector.Find(System.Boolean)'""").fetchall()
                self.assertEqual(len(exact), 1)
                self.assertIn("filtered: Use filters", exact[0][0])
                self.assertIn("Inclusive limit.", exact[0][0])
                self.assertEqual(conn.execute("""SELECT count(*) FROM chunks_fts JOIN chunks c ON c.id=chunks_fts.rowid
                    WHERE chunks_fts MATCH 'processing' AND c.doc_type='api'""").fetchone(), (0,))

    def test_mixed_versions_cannot_replace_a_working_index(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            db = root / "index.db"
            db.write_bytes(b"previous index")
            for version in ["9.5", "9.6"]:
                (root / f"{version}.htm").write_text(page("Concepts", "guide", "<p>Body</p>", version), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "different VisionPro releases"):
                build_index(db, [(root, None)])
            self.assertEqual(db.read_bytes(), b"previous index")


if __name__ == "__main__":
    unittest.main()
