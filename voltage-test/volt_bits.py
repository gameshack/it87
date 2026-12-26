#!/usr/bin/env python3
"""Do the two extra bits per voltage of the IT8689E and IT8696E belong to the voltages the driver gives them to?

Usage: python3 volt_bits.py [minutes]        default 30, stops earlier when every voltage is settled
       python3 volt_bits.py --csv FILE       evaluates a file from an earlier run

Needs the it87 driver from this branch, but not root. It only reads /sys/class/hwmon/*/in*_input.
Please use the PC meanwhile: a game or a memory test for a while, then nothing for a while. The voltages have to move.

How it decides: the driver shows (register * 4 + two bits) * 3 mV. When the register goes up by one, the right two
bits fall from 3 (or 2) to 0 (or 1), so the value moves by 1 to 3 steps of 3 mV. Any other two bits don't know of it:
1 step has a chance of 1 in 16, 1 or 2 of 3 in 16, 1 to 3 of 6 in 16. "Shown" means that chance would do as well less
than once in 100,000 tests.
"""
import csv
import glob
import math
import os
import signal
import sys
import time

INPUTS = (0, 1, 2, 3, 4, 5, 6, 8)       # in7 has no extra bits


def find():
    for path in sorted(glob.glob("/sys/class/hwmon/hwmon*")):
        try:
            with open(os.path.join(path, "name"), encoding="ascii") as f:
                name = f.read().strip()
        except OSError:
            continue
        if name in ("it8689", "it8696"):
            return path, name
    return None, None


def read(path, n):
    try:
        with open(os.path.join(path, f"in{n}_input"), encoding="ascii") as f:
            return int(f.read())
    except (OSError, ValueError):
        return None


def chance(moves):
    """The chance that two bits of something else would do as well."""
    steps, best = len(moves), 1.0
    for limit in (1, 2, 3):
        p, close = limit * (limit + 1) / 32, sum(m <= limit for m in moves)
        best = min(best, 3 * sum(math.comb(steps, k) * p ** k * (1 - p) ** (steps - k) for k in range(close, steps + 1)))
    return best


def judge(values):
    """values: one input's readings in steps of 3 mV -> (moves when the register goes up or down by one, verdict)"""
    moves = [(b - a) * (b // 4 - a // 4) for a, b in zip(values, values[1:]) if abs(b // 4 - a // 4) == 1]
    if not moves:
        return moves, "never moved by a step"
    if sum(m <= 3 for m in moves) >= 0.9 * len(moves):
        return moves, "shown" if chance(moves) < 1e-5 else "fits, but too few steps"
    return moves, "too few steps" if len(moves) < 20 else "too unsteady to tell"


def unsettled(readings):
    """The inputs that aren't settled. When two are left, one that never leaves its register value and one that moves a
    lot, their bits can't be swapped if the still one's never take one of the four values: a moving voltage's take all."""
    columns = list(zip(*readings))
    left = [i for i, c in enumerate(columns) if judge(c)[1] != "shown"]
    if len(left) == 2 and len(readings) >= 300:
        still, moving = sorted((columns[i] for i in left), key=lambda c: len({v // 4 for v in c}))
        spread = [sum(v % 4 == b for v in moving) for b in range(4)]
        if len({v // 4 for v in still}) == 1 and len({v // 4 for v in moving}) >= 6 and len({v % 4 for v in still}) < 4 and min(spread) > len(readings) / 10:
            return []
    return left


def report(readings, inputs):
    print(f"{len(readings)} readings. Steps: how often the register moved by one. Close: how often the value then moved by 1, 2 or 3 only.")
    shown = 0
    for i, n in enumerate(inputs):
        values = [r[i] for r in readings]
        moves, text = judge(values)
        shown += text == "shown"
        print(f"  in{n}: value {min(values):4}-{max(values):<4} {len(moves):4} steps, {moves.count(1):3} by 1, {sum(m <= 3 for m in moves):3} close: {text}")
    if shown < len(inputs) and not unsettled(readings):
        print("  The two left can't be swapped: one never left its register value and its bits never take one of the four values, the other moves all the time and its bits take all four. All settled.")
    return shown


def stop(*_):
    raise KeyboardInterrupt


def main(argv):
    if len(argv) > 2 and argv[1] == "--csv":
        with open(argv[2], encoding="ascii", newline="") as f:
            rows = list(csv.reader(f))
        report([[int(x) for x in r] for r in rows[1:]], [int(h[2:]) for h in rows[0]])
        return 0
    minutes = float(argv[1]) if len(argv) > 1 else 30
    path, chip = find()
    if not path:
        print("No it8689 or it8696 found in /sys/class/hwmon. Is the it87 driver loaded?")
        return 1
    inputs = [n for n in INPUTS if read(path, n) is not None]
    # the driver doubles its internal voltages (they have a label, such as Vbat): 6 mV per step
    step = {n: 6 if os.path.exists(os.path.join(path, f"in{n}_label")) else 3 for n in inputs}
    board = ""
    try:
        with open("/sys/class/dmi/id/board_name", encoding="utf-8") as f:
            board = f.read().strip()
    except OSError:
        pass
    print(f"{board}, {chip}: reading {', '.join(f'in{n}' for n in inputs)} for up to {minutes:g} min. Ctrl+C stops.")
    readings, end = [], time.time() + 60 * minutes
    name = time.strftime(f"volt-bits-{chip}-%Y%m%d-%H%M%S.csv")
    signal.signal(signal.SIGTERM, stop)
    if hasattr(signal, "SIGHUP"):
        signal.signal(signal.SIGHUP, stop)          # the terminal is closed
    file = open(name, "w", encoding="ascii", newline="", buffering=1)       # written as the test goes on
    table = csv.writer(file)
    table.writerow([f"in{n}" for n in inputs])
    try:
        while time.time() < end:
            raw = [read(path, n) for n in inputs]
            if None not in raw:
                if any(v % step[n] for v, n in zip(raw, inputs)):
                    print("\nThese values aren't steps of 3 mV. Is this the driver with the change?")
                    return 1
                row = [v // step[n] for v, n in zip(raw, inputs)]
                if not readings or readings[-1] != row:
                    readings.append(row)
                    table.writerow(row)
            if len(readings) > 20 and all(v % 4 == 0 for r in readings for v in r):
                print("\nAll values are steps of 12 mV: this driver doesn't have the change.")
                return 1
            left = [f"in{inputs[i]}" for i in unsettled(readings)] if len(readings) % 10 == 0 else None
            if left is not None and readings:
                print(f"\r{max(0, end - time.time()) / 60:3.0f} min left, {len(readings)} readings, open: {', '.join(left) or 'none'}".ljust(100), end="", flush=True)
                if not left:
                    break
            time.sleep(0.5)
    except KeyboardInterrupt:
        pass
    finally:
        file.close()
    print()
    if not readings:
        return 1
    report(readings, inputs)
    print(f"Readings: {os.path.abspath(name)}")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
