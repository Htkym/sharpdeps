import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from measure_v1 import LIMITS, RECALL, evaluate


class ComparisonGateTests(unittest.TestCase):
    def setUp(self):
        self.rows = [
            {"arm": arm, "round": index, "declaration": True, "truncations": 0,
             **{metric: limit * (0.5 if arm == "sharpdeps" else 1) for metric, limit in LIMITS.items()},
             **{key: arm == "sharpdeps" or key != "di" for key in RECALL}}
            for index in range(5) for arm in ("sharpdeps", "codegraph")
        ]

    def test_all_rounds_and_both_arms_are_required(self):
        self.assertEqual([], evaluate(self.rows)["failures"])
        with self.assertRaises(ValueError):
            evaluate(self.rows[:-1])
        self.rows[-1]["round"] = 3
        with self.assertRaises(ValueError):
            evaluate(self.rows)

    def test_one_missed_binding_or_truncated_response_fails_even_when_medians_pass(self):
        self.rows[0]["bridge"] = False
        self.rows[4]["truncations"] = 1
        self.rows[7]["declaration"] = False
        self.assertCountEqual(["round 0: missing bridge", "round 2: truncated responses",
                               "codegraph round 3: declaration not found"], evaluate(self.rows)["failures"])

    def test_both_absolute_cutoff_and_relative_wins_are_enforced(self):
        for row in self.rows:
            row["edit_ms"] = 1300 if row["arm"] == "sharpdeps" else 1500
            row["noop_ms"] = 90
            row["di"] = True
        self.assertCountEqual(["edit_ms exceeds 1200", "noop_ms did not beat CodeGraph",
                               "Combined recall did not beat CodeGraph"], evaluate(self.rows)["failures"])
