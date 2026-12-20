#!/usr/bin/env python3
"""Unit tests for scripts/check_docs_links.py.

Covers the documented scope: single-line inline Markdown links/images with
optional angle brackets and titles, fenced/inline-code exclusion, fragment and
query stripping, and broken-link reporting. Uses a temporary ROOT so the real
repository is never scanned or modified.
"""

from __future__ import annotations

import contextlib
import importlib.util
import io
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parent / "check_docs_links.py"


def load_module():
    spec = importlib.util.spec_from_file_location("check_docs_links", SCRIPT)
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(module)
    return module


class LinkCheckerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.cdl = load_module()
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        self.cdl.ROOT = self.root
        self.cdl.SCAN_ROOTS = ["README.md"]
        self.cdl.SKIP_DIR_NAMES = {".git", "node_modules"}

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def _write(self, relative: str, text: str) -> Path:
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
        return path

    def _links(self, text: str):
        path = self._write("doc.md", text)
        return [href for _, href in self.cdl.iter_links(path)]

    def test_supported_inline_link_forms(self) -> None:
        hrefs = self._links(
            "\n".join(
                [
                    "[plain](plain.md)",
                    "![image](pic.png)",
                    "[angle](<with space.md>)",
                    '[title](titled.md "a title")',
                    "[frag](target.md#section)",
                    "[query](target.md?x=1)",
                ]
            )
        )
        self.assertEqual(
            hrefs,
            [
                "plain.md",
                "pic.png",
                "with space.md",
                "titled.md",
                "target.md#section",
                "target.md?x=1",
            ],
        )

    def test_fenced_and_inline_code_are_excluded(self) -> None:
        text = "\n".join(
            [
                "```md",
                "[in-fence](fenced.md)",
                "```",
                "`[inline](inline.md)`",
                "[real](real.md)",
            ]
        )
        self.assertEqual(self._links(text), ["real.md"])

    def test_validate_reports_broken_link(self) -> None:
        self._write("ok.md", "ok\n")
        self._write("README.md", "[good](ok.md)\n[bad](missing.md)\n")
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = self.cdl.validate(False)
        self.assertEqual(code, 1)
        self.assertIn("missing.md", out.getvalue())

    def test_validate_passes_for_resolvable_links_and_skips_external(self) -> None:
        self._write("ok.md", "ok\n")
        self._write(
            "README.md",
            "[good](ok.md#section)\n[external](https://example.com)\n[anchor](#local)\n",
        )
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = self.cdl.validate(False)
        self.assertEqual(code, 0, msg=out.getvalue())

    def test_archive_is_skipped_unless_requested(self) -> None:
        self.cdl.SCAN_ROOTS = ["docs"]
        self._write("docs/archive/202611/old.md", "[bad](gone.md)\n")
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(self.cdl.validate(False), 0)
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(self.cdl.validate(True), 1)
        self.assertIn("gone.md", out.getvalue())


if __name__ == "__main__":
    unittest.main()
