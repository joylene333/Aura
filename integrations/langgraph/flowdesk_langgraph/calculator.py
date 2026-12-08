"""Exact arithmetic for the chat agent, so it never works numbers out in its head.

`calculate` evaluates one arithmetic expression in decimal (0.1 + 0.2 is 0.3, as on paper), with a fixed set of
operators and functions. It parses the expression and walks the syntax tree itself: nothing in it is ever run as
code, and names, attributes, strings and other Python are refused.
"""

from __future__ import annotations

import ast
import decimal
from decimal import Decimal

from langchain.tools import tool

MAX_LENGTH = 2000
"""Longer expressions are refused."""

MAX_NODES = 500
"""Expressions with more parts than this are refused."""

MAX_DIGITS = 1000
"""Results and intermediate values with more digits before the decimal point than this are refused."""

MAX_EXPONENT = 1000
"""The largest power allowed, positive or negative."""

_CONTEXT = decimal.Context(prec=34, rounding=decimal.ROUND_HALF_EVEN, Emax=MAX_DIGITS + 100, Emin=-(MAX_DIGITS + 100),
                           traps=[decimal.DivisionByZero, decimal.InvalidOperation, decimal.Overflow])

CALCULATE_DESCRIPTION = """\
Works out an arithmetic expression exactly, in decimal, for example `19.99 * 3`, `round(1250 * 0.075, 2)` or
`sum([12.50, 7.25, 3.10])`. Use it for every calculation instead of working numbers out yourself: totals, tax,
discounts, percentages (write 15% as 0.15), conversions. Write numbers without thousands separators or currency
signs. Operators: + - * / // % ** and parentheses. Functions: round(x, places) (halves round away from zero, as
in accounting), abs, min, max, sum, sqrt. When the result goes into a spreadsheet, prefer giving FlowDesk a formula
so the sheet stays live; use this for values that go into forms and for answers in the chat."""


class CalculationError(ValueError):
    """The expression is not one the calculator accepts, or has no result (division by zero, too large)."""


def calculate(expression: str) -> str:
    """The exact value of an arithmetic expression, as plain decimal text (no exponent)."""
    if not isinstance(expression, str) or not expression.strip():
        raise CalculationError("the expression is empty")
    if len(expression) > MAX_LENGTH:
        raise CalculationError(f"the expression is longer than {MAX_LENGTH} characters")
    source = expression.strip()
    try:
        tree = ast.parse(source, mode="eval")
    except SyntaxError as error:
        raise CalculationError(f"it is not an arithmetic expression ({error.msg})") from None
    if sum(1 for _ in ast.walk(tree)) > MAX_NODES:
        raise CalculationError(f"the expression has more than {MAX_NODES} parts")
    try:
        with decimal.localcontext(_CONTEXT):
            value = _number(_evaluate(tree.body, source))
            return _text(value)
    except decimal.DivisionByZero:
        raise CalculationError("division by zero") from None
    except decimal.Overflow:
        raise CalculationError(f"a value has more than {MAX_DIGITS} digits") from None
    except decimal.InvalidOperation:
        raise CalculationError("the result is undefined") from None


def _evaluate(node: ast.AST, source: str) -> Decimal | list[Decimal]:
    if isinstance(node, ast.Constant):
        if isinstance(node.value, bool) or not isinstance(node.value, (int, float)):
            raise CalculationError("only numbers are allowed")
        # The number as written, so 10.10 keeps its places and 0.1 is exactly one tenth.
        return _checked(Decimal(ast.get_source_segment(source, node) or str(node.value)))
    if isinstance(node, ast.UnaryOp) and isinstance(node.op, (ast.UAdd, ast.USub)):
        operand = _number(_evaluate(node.operand, source))
        return operand if isinstance(node.op, ast.UAdd) else -operand
    if isinstance(node, ast.BinOp):
        left, right = _number(_evaluate(node.left, source)), _number(_evaluate(node.right, source))
        return _checked(_binary(node.op, left, right))
    if isinstance(node, (ast.List, ast.Tuple)):
        return [_number(_evaluate(item, source)) for item in node.elts]
    if isinstance(node, ast.Call):
        return _checked(_call(node, source))
    raise CalculationError(f"'{ast.unparse(node)}' is not allowed: only numbers, + - * / // % **, parentheses and "
                           "round, abs, min, max, sum and sqrt")


def _binary(op: ast.operator, left: Decimal, right: Decimal) -> Decimal:
    if isinstance(op, ast.Add):
        return left + right
    if isinstance(op, ast.Sub):
        return left - right
    if isinstance(op, ast.Mult):
        return left * right
    if isinstance(op, ast.Div):
        return left / right
    if isinstance(op, ast.FloorDiv):
        return (left / right).to_integral_value(rounding=decimal.ROUND_FLOOR)
    if isinstance(op, ast.Mod):
        # As in Python and spreadsheets' MOD: the result has the sign of the divisor.
        return left - right * (left / right).to_integral_value(rounding=decimal.ROUND_FLOOR)
    if isinstance(op, ast.Pow):
        if right != right.to_integral_value():
            if left < 0:
                raise CalculationError("a negative number cannot be raised to a fractional power")
            return left ** right
        if abs(right) > MAX_EXPONENT:
            raise CalculationError(f"powers above {MAX_EXPONENT} are not allowed")
        if left == 0 and right < 0:
            raise decimal.DivisionByZero()
        return left ** int(right)
    raise CalculationError(f"the operator '{type(op).__name__}' is not allowed")


_FUNCTIONS = {"round", "abs", "min", "max", "sum", "sqrt"}


def _call(node: ast.Call, source: str) -> Decimal:
    if not isinstance(node.func, ast.Name) or node.keywords:
        raise CalculationError(f"'{ast.unparse(node)}' is not allowed: call round, abs, min, max, sum or sqrt with plain arguments")
    name = node.func.id
    if name not in _FUNCTIONS:
        raise CalculationError(f"'{name}' is not a function the calculator has: use round, abs, min, max, sum or sqrt")
    args = [_evaluate(arg, source) for arg in node.args]
    if name in ("min", "max", "sum"):
        values = args[0] if len(args) == 1 and isinstance(args[0], list) else [_number(a) for a in args]
        if not values:
            raise CalculationError(f"{name} needs at least one number")
        if name == "sum":
            total = Decimal(0)
            for value in values:
                total += value
            return total
        return min(values) if name == "min" else max(values)
    numbers = [_number(a) for a in args]
    if name == "abs" and len(numbers) == 1:
        return abs(numbers[0])
    if name == "sqrt" and len(numbers) == 1:
        if numbers[0] < 0:
            raise CalculationError("the square root of a negative number is not a real number")
        return numbers[0].sqrt()
    if name == "round" and len(numbers) in (1, 2):
        places = numbers[1] if len(numbers) == 2 else Decimal(0)
        if places != places.to_integral_value() or abs(places) > 30:
            raise CalculationError("round takes a whole number of places, from -30 to 30")
        return numbers[0].quantize(Decimal(1).scaleb(-int(places)), rounding=decimal.ROUND_HALF_UP)
    raise CalculationError(f"{name} was given the wrong number of arguments")


def _number(value: Decimal | list[Decimal]) -> Decimal:
    if isinstance(value, list):
        raise CalculationError("a list can only be given to min, max or sum")
    return value


def _checked(value: Decimal) -> Decimal:
    if value.is_finite() and value != 0 and value.adjusted() >= MAX_DIGITS:
        raise CalculationError(f"a value has more than {MAX_DIGITS} digits")
    return value


def _text(value: Decimal) -> str:
    """Plain decimal text: 1E+3 is 1000, -0 is 0, and trailing zeros after the point are kept (12.50 stays 12.50)."""
    if value == 0:
        value = abs(value)
    return format(value, "f")


def create_calculator_tool(name: str = "calculate"):
    """A LangChain tool around `calculate`. Errors come back as text the model can act on."""

    @tool(name, description=CALCULATE_DESCRIPTION)
    def calculate_tool(expression: str) -> str:
        try:
            return calculate(expression)
        except CalculationError as error:
            return f"Could not calculate {expression!r}: {error}."

    return calculate_tool
