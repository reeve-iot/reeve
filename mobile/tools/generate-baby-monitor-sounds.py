#!/usr/bin/env python3

import math
import os
import struct
import wave

RATE = 22050
SECONDS = 2
PEAK = 0.8 * 32767
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "Reeve.Mobile", "Platforms", "Android", "Resources", "raw")


def ramp(index, count, edge):
    return min(1.0, index / edge, (count - 1 - index) / edge)


def chime():
    period = RATE
    samples = []
    for i in range(RATE * SECONDS):
        t = (i % period) / RATE
        value = 0.0
        for start, freq in ((0.0, 660.0), (0.5, 880.0)):
            if t >= start:
                age = t - start
                value += math.exp(-age / 0.18) * math.sin(2 * math.pi * freq * age)
        samples.append(value / 1.4 * ramp(i % period, period, 200))
    return samples


def pulse():
    period = RATE // 2
    on = int(RATE * 0.2)
    samples = []
    for i in range(RATE * SECONDS):
        n = i % period
        if n >= on:
            samples.append(0.0)
            continue
        square = math.tanh(4.0 * math.sin(2 * math.pi * 1000.0 * n / RATE))
        samples.append(square * ramp(n, on, 110))
    return samples


def write(name, samples):
    path = os.path.normpath(os.path.join(OUT, name))
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with wave.open(path, "wb") as handle:
        handle.setnchannels(1)
        handle.setsampwidth(2)
        handle.setframerate(RATE)
        handle.writeframes(b"".join(struct.pack("<h", int(round(s * PEAK))) for s in samples))


if __name__ == "__main__":
    write("baby_monitor_chime.wav", chime())
    write("baby_monitor_pulse.wav", pulse())
