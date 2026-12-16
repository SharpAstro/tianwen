"""Pins how plan-issue-report.py reads GitHub: a server error (HTTP 5xx, "please try resubmitting") is tried again a
bounded number of times, then reported as "GitHub's API could not be read" (never as a plan error); a 4xx fails at once.
No network, no real `gh`, and no real wait: the process runner and the sleep are injected.
Run with `python -m unittest tools/test_plan_issue_report.py` (or `python -m unittest discover -s tools -p "test_plan*.py"`)."""
import importlib.util
import io
import json
import os
import subprocess
import unittest
from contextlib import redirect_stdout
from unittest import mock

_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "plan-issue-report.py")
_spec = importlib.util.spec_from_file_location("plan_issue_report", _PATH)
report = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(report)

HTTP_503 = ("HTTP 503: No server is currently available to service your request. Sorry about that. Please try "
            "resubmitting your request and contact us if the problem persists. (https://api.github.com/graphql)")
HTTP_404 = "HTTP 404: Not Found (https://api.github.com/repos/SharpAstro/tianwen/milestones)"


class FakeGh:
    """Answers each call with the next scripted (exit code, stdout, stderr) and counts the calls."""

    def __init__(self, *answers):
        self.answers = list(answers)
        self.calls = []

    def __call__(self, cmd, **kwargs):
        self.calls.append(cmd)
        code, out, err = self.answers[len(self.calls) - 1]
        return subprocess.CompletedProcess(cmd, code, out, err)


class Sleeps:
    def __init__(self):
        self.pauses = []

    def __call__(self, seconds):
        self.pauses.append(seconds)


class GhReadTests(unittest.TestCase):
    def setUp(self):
        # On a runner GITHUB_ACTIONS is true and gh() would print a real ::error command to the job; only the one
        # test about the annotation sets it.
        patcher = mock.patch.dict(os.environ)
        patcher.start()
        self.addCleanup(patcher.stop)
        os.environ.pop("GITHUB_ACTIONS", None)

    def test_a_503_then_success_returns_the_data_after_two_attempts(self):
        run, sleep = FakeGh((1, "", HTTP_503), (0, json.dumps([{"number": 7}]), "")), Sleeps()
        self.assertEqual(report.gh("issue", "list", run=run, sleep=sleep), [{"number": 7}])
        self.assertEqual(len(run.calls), 2)
        self.assertEqual(len(sleep.pauses), 1)

    def test_three_server_errors_end_with_the_api_could_not_be_read_and_a_non_zero_exit(self):
        run, sleep = FakeGh((1, "", HTTP_503), (1, "", "HTTP 502: Bad Gateway"), (1, "", HTTP_503)), Sleeps()
        with self.assertRaises(SystemExit) as raised:
            report.gh("issue", "list", run=run, sleep=sleep)
        self.assertEqual(len(run.calls), 3)
        self.assertEqual(len(sleep.pauses), 2)
        self.assertIsInstance(raised.exception.code, str)         # a string code exits 1
        self.assertIn("GitHub's API could not be read", raised.exception.code)
        self.assertIn("not a problem in the plans", raised.exception.code)
        self.assertIn("HTTP 503", raised.exception.code)

    def test_the_failure_is_annotated_as_the_api_in_actions(self):
        run, sleep = FakeGh(*[(1, "", HTTP_503)] * 3), Sleeps()
        out = io.StringIO()
        os.environ["GITHUB_ACTIONS"] = "true"
        with redirect_stdout(out), self.assertRaises(SystemExit):
            report.gh("issue", "list", run=run, sleep=sleep)
        self.assertRegex(out.getvalue(), r"^::error title=GitHub's API could not be read::")

    def test_the_annotation_escapes_newlines_and_names_the_subcommand_only(self):
        body = "HTTP 503: first line\nsecond line 100%\nthird line"
        run, sleep = FakeGh(*[(1, "", body)] * 3), Sleeps()
        out = io.StringIO()
        os.environ["GITHUB_ACTIONS"] = "true"
        with redirect_stdout(out), self.assertRaises(SystemExit):
            report.gh("issue", "list", "--repo", "SharpAstro/tianwen", run=run, sleep=sleep)
        line = out.getvalue()
        self.assertEqual(line.count("\n"), 1)                      # one workflow command, one line
        self.assertIn("%0Asecond line 100%25%0Athird line", line)
        self.assertIn("gh issue list got a server error", line)

    def test_nothing_is_printed_to_stdout_outside_actions(self):
        run, sleep = FakeGh(*[(1, "", HTTP_503)] * 3), Sleeps()
        out = io.StringIO()
        with redirect_stdout(out), self.assertRaises(SystemExit):
            report.gh("issue", "list", run=run, sleep=sleep)
        self.assertEqual(out.getvalue(), "")

    def test_please_try_resubmitting_without_a_status_is_a_server_error_too(self):
        run, sleep = FakeGh((1, "", "Please try resubmitting your request"), (0, "[]", "")), Sleeps()
        self.assertEqual(report.gh("api", "x", run=run, sleep=sleep), [])
        self.assertEqual(len(run.calls), 2)

    def test_a_4xx_fails_at_once_after_one_attempt(self):
        run, sleep = FakeGh((1, "", HTTP_404)), Sleeps()
        with self.assertRaises(SystemExit) as raised:
            report.gh("api", "repos/x", run=run, sleep=sleep)
        self.assertEqual(len(run.calls), 1)
        self.assertEqual(sleep.pauses, [])
        self.assertIn("HTTP 404", raised.exception.code)
        self.assertNotIn("could not be read", raised.exception.code)

    def test_the_pauses_are_taken_through_the_injected_sleep(self):
        run, sleep = FakeGh(*[(1, "", HTTP_503)] * 3), Sleeps()
        with self.assertRaises(SystemExit):
            report.gh("issue", "list", run=run, sleep=sleep)
        self.assertEqual(sleep.pauses, list(report.GH_RETRY_PAUSES))
        self.assertEqual(len(report.GH_RETRY_PAUSES) + 1, report.GH_ATTEMPTS)


class PriorityReadTests(unittest.TestCase):
    """The Priority read goes through the same helper (so it is retried) and still only warns when it cannot read."""

    def test_a_persistent_503_is_a_warning_and_no_priorities(self):
        run, sleep = FakeGh(*[(1, "", HTTP_503)] * 3), Sleeps()
        self.assertEqual(report.priorities(run=run, sleep=sleep), {})
        self.assertEqual(len(run.calls), 3)

    def test_a_503_then_a_page_is_read(self):
        page = {"data": {"repository": {"issues": {"pageInfo": {"hasNextPage": False, "endCursor": None}, "nodes": [
            {"number": 5, "issueFieldValues": {"nodes": [{"value": "High", "field": {"name": "Priority"}}]}}]}}}}
        run, sleep = FakeGh((1, "", HTTP_503), (0, json.dumps(page), "")), Sleeps()
        self.assertEqual(report.priorities(run=run, sleep=sleep), {5: "high"})


class LinksAheadTests(unittest.TestCase):
    """A link to a heading an open PR adds is a warning that names the PR; one no PR adds stays an error (#2705)."""

    PLAN = "docs/plans/star-remover-training.md"
    LINK = ("star-remover-training", "r15-a-wider-view", 2702)

    def findings(self, patch, dead=(LINK,), path=PLAN):
        self.run_gh = FakeGh((0, json.dumps([{"number": 2703, "files": [{"path": path}]}]), ""),
                             (0, json.dumps([[{"filename": path, "patch": patch}]]), ""))
        return report.anchor_findings(list(dead), run=self.run_gh, sleep=Sleeps())

    def test_a_heading_an_open_pr_adds_is_a_warning_that_names_the_pr(self):
        found, = self.findings("@@ -1,2 +1,4 @@\n # Star remover\n+## R15: a wider view\n+\n+Text.")
        self.assertEqual((found["level"], found["kind"], found["plan"], found["issue"]),
                         ("WARN", "anchor-ahead", "star-remover-training", 2702))
        self.assertIn("#2703", found["msg"])

    def test_a_heading_the_pr_takes_away_is_still_an_error(self):
        found, = self.findings("@@ -1,2 +1,2 @@\n-## R15: a wider view\n+## R15: a wider view, done")
        self.assertEqual((found["level"], found["kind"]), ("ERROR", "dead-anchor"))

    def test_a_heading_a_branch_from_before_a_rename_still_holds_is_still_an_error(self):
        found, = self.findings("@@ -1,3 +1,3 @@\n ## R15: a wider view\n-old text\n+new text")
        self.assertEqual(found["level"], "ERROR")

    def test_a_heading_a_pr_only_moves_is_still_an_error(self):
        found, = self.findings("@@ -1,2 +1,2 @@\n-## R15: a wider view\n text\n+## R15: a wider view")
        self.assertEqual(found["level"], "ERROR")

    def test_a_pr_on_another_plan_is_not_read(self):
        found, = self.findings("+## R15: a wider view", path="docs/plans/denoiser-training.md")
        self.assertEqual(found["level"], "ERROR")
        self.assertEqual(len(self.run_gh.calls), 1)

    def test_a_diff_github_leaves_out_is_still_an_error(self):
        found, = self.findings(None)
        self.assertEqual(found["level"], "ERROR")

    def test_no_dead_link_asks_github_nothing(self):
        self.assertEqual(self.findings("", dead=()), [])
        self.assertEqual(self.run_gh.calls, [])

    def test_open_prs_that_cannot_be_read_leave_the_error_and_do_not_end_the_run(self):
        found, = report.anchor_findings([self.LINK], run=FakeGh((1, "", HTTP_404)), sleep=Sleeps())
        self.assertEqual(found["level"], "ERROR")


if __name__ == "__main__":
    unittest.main()
