"""Example eval: ask the local model two questions, score with a judge (GEval) and an exact-match check.

    .venv\\Scripts\\deepeval test run test_example.py
"""
import pytest

from local import model

from deepeval import assert_test
from deepeval.metrics import GEval, PatternMatchMetric
from deepeval.test_case import LLMTestCase, SingleTurnParams

CASES = [
    ("What is the capital of Australia? Answer in one sentence.", "Canberra is the capital of Australia.", r"(?is).*\bCanberra\b.*"),
    ("A shop sells pens at 3 for $2. How much do 12 pens cost? Give the final amount.", "12 pens cost $8.", r"(?s).*\$?\b8(\.00)?\b.*"),
]

subject, judge = model("EVAL"), model("JUDGE")
correctness = GEval(
    name="Correctness",
    criteria="Is the actual output factually correct and consistent with the expected output?",
    evaluation_params=[SingleTurnParams.INPUT, SingleTurnParams.ACTUAL_OUTPUT, SingleTurnParams.EXPECTED_OUTPUT],
    model=judge,
    threshold=0.6,
)


@pytest.mark.parametrize("question,expected,pattern", CASES)
def test_answers(question, expected, pattern):
    answer, _cost = subject.generate(question)
    case = LLMTestCase(input=question, actual_output=answer, expected_output=expected)
    assert_test(case, [correctness, PatternMatchMetric(pattern=pattern)])
