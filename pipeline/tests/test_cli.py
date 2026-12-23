"""CLI helper tests."""

from __future__ import annotations

import argparse
import json

import pytest

from qa_pipeline.cli import (
    _errors_path, _prune_orphans, _read_stage0_errors, build_parser, cmd_index,
    cmd_stage1, drop_excluded, live_index_refusal,
)
from qa_pipeline.io_utils import doc_id


def _write_errors(root, payload):
    path = _errors_path(root)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(payload), encoding="utf-8", newline="\n")
    return path


class TestStage0Errors:
    """The queue reads a committed artifact, not a gitignored runs/ manifest.

    The previous implementation globbed ``runs/`` — which ``.gitignore``
    excludes — so a fresh clone or the prod host rebuilt an empty queue and
    silently dropped the parse errors. ``errors.json`` is rewritten wholesale
    by every unfiltered run, so superseded corpus states cannot leak either.
    """

    def test_reads_recorded_errors(self, tmp_path):
        _write_errors(tmp_path, {"filtered": False, "files": [
            {"source_file": "2026/new.docx", "error": "BadZipFile: not a zip"}]})
        got = _read_stage0_errors(tmp_path)
        assert [f["source_file"] for f in got["files"]] == ["2026/new.docx"]

    def test_missing_file_is_empty_not_an_error(self, tmp_path):
        assert _read_stage0_errors(tmp_path) == {"filtered": False, "files": []}

    def test_filtered_flag_survives(self, tmp_path):
        _write_errors(tmp_path, {"filtered": True, "files": []})
        assert _read_stage0_errors(tmp_path)["filtered"] is True


class TestPruneOrphans:
    """A shrinking corpus must not leave ghost outputs behind: stage1 walks
    the output tree, so a stale .txt would keep producing a record forever
    and a byte-identical rerun could never detect it."""

    def test_removes_only_unexpected_files(self, tmp_path):
        keep = tmp_path / "2023" / "keep.txt"
        drop = tmp_path / "2023" / "gone.txt"
        keep.parent.mkdir(parents=True)
        keep.write_text("x", encoding="utf-8", newline="\n")
        drop.write_text("x", encoding="utf-8", newline="\n")

        assert _prune_orphans(tmp_path, {keep}) == 1
        assert keep.exists()
        assert not drop.exists()

    def test_removes_emptied_directories(self, tmp_path):
        stale = tmp_path / "2022" / "old.txt"
        stale.parent.mkdir(parents=True)
        stale.write_text("x", encoding="utf-8", newline="\n")

        assert _prune_orphans(tmp_path, set()) == 1
        assert not (tmp_path / "2022").exists()

    def test_missing_root_is_a_noop(self, tmp_path):
        assert _prune_orphans(tmp_path / "nope", set()) == 0


class TestStage1ExcludesUnanswerableDocs:
    """Docs without expert replies and blank
    docs are excluded from documents.jsonl (tallied in summary.json), not
    sent to the review queue — there is nothing left to decide about them."""

    def _build_stage0(self, root):
        text = root / "stage0" / "text" / "2023"
        text.mkdir(parents=True)
        (text / "note.txt").write_text(
            "A plain note about creatine loading.\n", encoding="utf-8")
        (text / "stub.txt").write_text(
            "From: [CUSTOMER]\nEmail: [EMAIL]\nQuestion: anything?\n",
            encoding="utf-8")
        (text / "blank.txt").write_text("\n", encoding="utf-8")

    def test_excluded_tallied_and_never_queued(self, tmp_path, capsys):
        self._build_stage0(tmp_path)
        assert cmd_stage1(argparse.Namespace(out=str(tmp_path), quiet=True)) == 0

        docs = [json.loads(l) for l in
                (tmp_path / "stage1" / "documents.jsonl").read_text(
                    encoding="utf-8").splitlines()]
        assert [d["source_file"] for d in docs] == ["2023/note.docx"]

        summary = json.loads(
            (tmp_path / "stage1" / "summary.json").read_text(encoding="utf-8"))
        assert summary["n_documents"] == 1
        assert summary["n_excluded"] == {
            "no_expert_answer": 1, "empty_document": 1}
        assert [e["source_file"] for e in summary["excluded_files"]] == [
            "2023/blank.docx", "2023/stub.docx"]

        queue = (tmp_path / "stage1" / "review_queue.jsonl").read_text(
            encoding="utf-8").splitlines()
        assert queue == []


class TestDropExcluded:
    def test_skips_a_ruled_document(self, tmp_path):
        kept, ruled = tmp_path / "2026" / "a.docx", tmp_path / "2026" / "b.docx"
        ruling = {doc_id("2026/b.docx"): "synthetic reason"}
        assert drop_excluded([kept, ruled], tmp_path, whole_corpus=True,
                             excluded=ruling, redacted={}) == [kept]

    def test_a_ruling_with_no_file_raises_on_a_whole_corpus_run(self, tmp_path):
        ruling = {doc_id("2026/gone.docx"): "synthetic reason"}
        with pytest.raises(ValueError, match="not in the corpus"):
            drop_excluded([], tmp_path, whole_corpus=True, excluded=ruling)

    def test_a_redaction_with_no_file_raises_on_a_whole_corpus_run(self, tmp_path):
        ruling = {doc_id("2026/gone.docx"): ((5, "0123456789abcdef", "[NAME]"),)}
        with pytest.raises(ValueError, match="not in the corpus"):
            drop_excluded([], tmp_path, whole_corpus=True, excluded={}, redacted=ruling)

    def test_a_filtered_run_cannot_prove_a_ruling_stale(self, tmp_path):
        ruling = {doc_id("2026/gone.docx"): "synthetic reason"}
        assert drop_excluded([], tmp_path, whole_corpus=False, excluded=ruling) == []


@pytest.mark.parametrize("flags, refused", [
    ([], True),
    (["--limit", "5"], True),
    (["--live"], False),
    (["--live", "--reset"], True),
    (["--index-name", "kb-test", "--reset"], False),
    (["--no-upload"], False),
    (["--no-embed"], False),
])
def test_only_an_explicit_run_changes_the_live_index(flags, refused):
    args = build_parser().parse_args(["index", *flags])
    assert (live_index_refusal(args) is not None) is refused


def test_a_refused_index_run_stops_before_any_work(tmp_path, capsys):
    # The missing input is the backstop: without the refusal, this run stops there.
    args = build_parser().parse_args(["index", "--chunks", str(tmp_path / "none")])
    assert cmd_index(args) == 2
    assert "--live" in capsys.readouterr().err
