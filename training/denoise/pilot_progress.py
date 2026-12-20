"""The lines a long job prints so that pilot reads it as moving (tianwen #2875, SharpAstro/pilot#262).

    from pilot_progress import progress, state
    progress(step, steps, "steps", "training v19d")     # pilot: progress 120/4000 steps: training v19d
    state("converged at step 3400")                      # pilot: state converged at step 3400

This is the one place a pilot line is worded in Python. The grammar is pilot's (README, "A job progress"; the parser is
ReportedProgress in src/Pilot.Node/Flights/JobProgressReaders.cs): numbers are invariant, a unit is one word, and a line
that does not match is no report. No torch and no numpy here, so any script and the torch-free tests can import it.
"""
import math
import re
from decimal import Decimal

_UNIT = re.compile(r"[A-Za-z_][\w.-]*\Z")


def _number(value, name):
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ValueError(f"{name} must be a number, not {value!r}")
    if isinstance(value, float) and not math.isfinite(value):
        raise ValueError(f"{name} must be finite, not {value!r}")
    if value < 0:
        raise ValueError(f"{name} must not be negative, not {value!r}")
    return value


def _text(value):
    """A number in invariant form: an int as is, a float with a point and no exponent."""
    if isinstance(value, int):
        return str(value)
    if value == int(value):
        return str(int(value))
    return format(Decimal(repr(value)), "f")


def _one_line(words):
    return " ".join(str(words).split())


def progress_line(done, total=None, unit=None, state=None):
    done = _number(done, "done")
    parts = _text(done)
    if total is not None:
        total = _number(total, "total")
        if done > total:
            raise ValueError(f"done {done!r} is above total {total!r}")
        parts += "/" + _text(total)
    if unit is not None:
        if not isinstance(unit, str) or not _UNIT.match(unit):
            raise ValueError(f"unit must be one word, not {unit!r}")
        parts += " " + unit
    line = "pilot: progress " + parts
    note = _one_line(state) if state is not None else ""
    return f"{line}: {note}" if note else line


def state_line(words):
    note = _one_line(words)
    if not note:
        raise ValueError("a state line needs words")
    return "pilot: state " + note


def progress(done, total=None, unit=None, state=None):
    print(progress_line(done, total, unit, state), flush=True)


def state(words):
    print(state_line(words), flush=True)
