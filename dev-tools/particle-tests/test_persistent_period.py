import math
import os
import sys

import numpy as np

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "app", "engine"))

import NiagaraPorter as NP

DT = NP.DT
T = np.arange(0, 39.9, DT)


def period(sig):
    found = NP.find_period(np.asarray(sig).reshape(len(T), -1))
    return None if found is None else found


def check_exact_period():
    found = period(np.sin(2 * np.pi * 1.25 * T))
    assert found is not None and abs(found["lag"] * DT - 0.8) < 1e-6, found


def check_fractional_period_gives_a_whole_multiple():
    found = period(np.sin(2 * np.pi * 1.3 * T))
    assert found is not None
    cycles = found["lag"] * DT * 1.3
    assert abs(cycles - round(cycles)) < 0.02, found


def check_warm_up_is_found():
    sig = np.where(T < 3, T / 3, 1.0) * np.sin(2 * np.pi * 1.0 * T)
    found = period(sig)
    assert found is not None and found["settle"] * DT > 2.5, found


def check_non_repeating_signals_are_refused():
    assert period(np.ones_like(T) * 0.5) is None
    assert period(np.minimum(T / 5, 1.0)) is None
    assert period(np.sin(2 * np.pi * T) + np.sin(2 * np.pi * math.sqrt(2) * T)) is None
    rng = np.random.default_rng(1)
    assert period(np.convolve(rng.standard_normal(len(T) + 30), np.ones(30) / 30, mode="valid")[:len(T)]) is None


def check_curve_rate_follows_the_signal():
    slow = np.sin(2 * np.pi * 0.5 * T[:240]).reshape(-1, 1)
    fast = np.sin(2 * np.pi * 5.0 * T[:240]).reshape(-1, 1)
    assert NP.curve_rate(slow) < NP.curve_rate(fast) <= NP.PERSIST_RATE_MAX


def check_velocity_spread_survives_a_zero_mean():
    rng = np.random.default_rng(2)
    grid = np.linspace(0, 1, NP.STREAM_POINTS)
    cube = rng.uniform(-25, 25, (60, NP.STREAM_POINTS, 3))
    cube[:, 0, :] = 0
    factor = np.ones(NP.STREAM_POINTS)
    added = cube.mean(axis=0) - factor[:, None] * cube[:, 0, :].mean(axis=0)
    spread = NP.velocity_spread(cube, grid, factor, cube[:, 0, :], added, 1.4)
    assert spread is not None and float(spread.max()) > 5.0
    still = np.zeros((60, NP.STREAM_POINTS, 3))
    assert NP.velocity_spread(still, grid, factor, still[:, 0, :], np.zeros((NP.STREAM_POINTS, 3)), 1.4) is None


if __name__ == "__main__":
    for name, fn in sorted(globals().items()):
        if name.startswith("check_"):
            fn()
            print("ok", name)
