"""The chat agent's calculator: exact decimal arithmetic, and nothing but arithmetic."""

import pytest

from flowdesk_langgraph import CalculationError, FlowDeskMiddleware, calculate, create_calculator_tool


@pytest.mark.parametrize(
    ("expression", "result"),
    [
        ("0.1 + 0.2", "0.3"),                      # decimal, not binary floating point
        ("19.99 * 3", "59.97"),
        ("12.50 + 7.25 + 3.10", "22.85"),
        ("10.10 + 0.40", "10.50"),                 # the places of money are kept
        ("4200 * 0.15", "630.00"),
        ("round(1250 * 0.075, 2)", "93.75"),
        ("round(2.5)", "3"),                       # halves round away from zero, as in accounting
        ("round(-2.5)", "-3"),
        ("round(1.005, 2)", "1.01"),               # exact: 1.005 is not 1.00499999...
        ("round(1234.5, -2)", "1200"),
        ("sum([1.1, 2.2, 3.3])", "6.6"),
        ("sum(1, 2, 3)", "6"),
        ("min(3, 1.5, 2)", "1.5"),
        ("max([3, 1.5, 2])", "3"),
        ("abs(-4.20)", "4.20"),
        ("sqrt(16)", "4"),
        ("2 ** 10", "1024"),
        ("2 ** -2", "0.25"),
        ("7 // 2", "3"),
        ("-7 // 2", "-4"),
        ("7 % 3", "1"),
        ("-7 % 3", "2"),
        ("-(3 - 5) * +2", "4"),
        ("1e3 + 1", "1001"),
        ("(100 - 15) / 100 * 80", "68.00"),
        ("0 * -1", "0"),
    ],
)
def test_arithmetic_is_exact(expression, result):
    assert calculate(expression) == result


def test_division_gives_34_significant_digits():
    assert calculate("1 / 3") == "0." + "3" * 34
    assert calculate("round(10 / 3, 2)") == "3.33"


@pytest.mark.parametrize(
    ("expression", "reason"),
    [
        ("__import__('os').system('id')", "not allowed"),
        ("open('/etc/passwd')", "not a function"),
        ("(1).__class__", "not allowed"),
        ("x + 1", "not allowed"),
        ("pi * 2", "not allowed"),
        ("'a' * 3", "only numbers"),
        ("True + 1", "only numbers"),
        ("1j * 2", "only numbers"),
        ("lambda: 1", "not allowed"),
        ("[i for i in range(9)]", "not allowed"),
        ("1 if 2 else 3", "not allowed"),
        ("1 < 2", "not allowed"),
        ("3 & 1", "not allowed"),
        ("round(1, places=2)", "plain arguments"),
        ("print(1)", "not a function"),
        ("1 / 0", "division by zero"),
        ("5 % 0", "division by zero"),
        ("0 ** -1", "division by zero"),
        ("10 ** 10 ** 10", "powers above"),
        ("10 ** 1000", "more than 1000 digits"),
        ("9 ** 999 * 9 ** 999", "more than 1000 digits"),
        ("sqrt(-1)", "not a real number"),
        ("(-8) ** 0.5", "fractional power"),
        ("round(1.5, 0.5)", "whole number of places"),
        ("sum([])", "at least one number"),
        ("[1, 2] + 1", "only be given to min, max or sum"),
        ("1 +", "not an arithmetic expression"),
        ("", "empty"),
        ("1+" * 1500 + "1", "longer than"),
        ("+".join(["1"] * 400), "more than 500 parts"),
    ],
)
def test_anything_but_arithmetic_is_refused(expression, reason):
    with pytest.raises(CalculationError, match=reason):
        calculate(expression)


def test_the_tool_answers_errors_in_words_the_model_can_act_on():
    tool = create_calculator_tool()
    assert tool.name == "calculate"
    assert "instead of working numbers out yourself" in tool.description
    assert tool.invoke({"expression": "19.99 * 3"}) == "59.97"
    assert tool.invoke({"expression": "1 / 0"}) == "Could not calculate '1 / 0': division by zero."


def test_the_middleware_adds_the_calculator_unless_turned_off():
    assert [t.name for t in FlowDeskMiddleware().tools] == ["run_on_desktop", "list_desktop_computers", "calculate"]
    assert [t.name for t in FlowDeskMiddleware(calculator=False).tools] == ["run_on_desktop", "list_desktop_computers"]
    run = FlowDeskMiddleware().tools[0]
    assert "work it out exactly first (with the calculate tool, if you\nhave it)" in run.description
