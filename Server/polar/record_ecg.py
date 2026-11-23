"""Record Polar ECG to CSV. Run --help for options.

Copied from Desktop/ECG/record_ecg.py (2026-11-19). Added --stop-file so the
experimenter panel (Server/polar_recorder.py) can stop a recording cleanly.
"""

import argparse
import asyncio
import csv
from collections import deque
from datetime import datetime, timezone
import math
from pathlib import Path
import sys
import time

from bleak import BleakScanner
from polar_python import PolarDevice


class LiveECGPlot:
    """Keep a bounded display buffer; update the GUI outside BLE callbacks."""

    def __init__(self, window, sample_rate=130):
        try:
            import matplotlib
            matplotlib.use("TkAgg")
            import matplotlib.pyplot as plt
        except ImportError as exc:
            raise RuntimeError(
                'Live plotting needs matplotlib and tkinter. Run: python -m pip install matplotlib'
            ) from exc
        self.plt = plt
        self.window = window
        self.sample_rate = sample_rate
        self.samples = 0
        capacity = math.ceil(window * sample_rate) + 1
        self.times = deque(maxlen=capacity)
        self.values = deque(maxlen=capacity)
        self.fig, self.ax = plt.subplots(figsize=(11, 4))
        self.fig.canvas.manager.set_window_title("Polar ECG - live recording")
        self.line, = self.ax.plot([], [], linewidth=0.9)
        self.ax.set(xlabel="Nominal elapsed time (s)", ylabel="ECG (microvolts)",
                    title="Live ECG | 130 Hz, 14-bit | close window to stop recording",
                    xlim=(0, window), ylim=(-1000, 1000))
        self.ax.grid(True, alpha=0.25)
        self.fig.tight_layout()
        plt.show(block=False)

    def append(self, packet):
        for value in packet.data:
            self.times.append(self.samples / self.sample_rate)
            self.values.append(value)
            self.samples += 1

    def update(self):
        if not self.plt.fignum_exists(self.fig.number):
            return False
        if self.times:
            right = max(self.window, self.times[-1])
            self.line.set_data(self.times, self.values)
            self.ax.set_xlim(right - self.window, right)
            low, high = min(self.values), max(self.values)
            margin = max(50, (high - low) * 0.1)
            self.ax.set_ylim(low - margin, high + margin)
        self.fig.canvas.draw_idle()
        self.fig.canvas.flush_events()
        return self.plt.fignum_exists(self.fig.number)

    def close(self):
        self.plt.close(self.fig)


class ECGWriter:
    """One row per sample; preserve packet boundaries and library timestamps."""

    def __init__(self, file, sample_rate):
        self.file = file
        self.sample_rate = sample_rate
        self.samples = 0
        self.packets = 0
        self.writer = csv.writer(file)
        self.writer.writerow([
            "sample_index", "nominal_elapsed_s", "ecg_uv", "packet_index",
            "sample_in_packet", "packet_timestamp_ns", "host_received_utc",
            "sample_rate_hz", "resolution_bits",
        ])
        file.flush()

    def write(self, packet):
        received = datetime.now(timezone.utc).isoformat(timespec="microseconds")
        for index, value in enumerate(packet.data):
            self.writer.writerow([
                self.samples, f"{self.samples / self.sample_rate:.9f}", value,
                self.packets, index, packet.timestamp, received,
                self.sample_rate, 14,
            ])
            self.samples += 1
        self.packets += 1
        self.file.flush()


async def record(args):
    print("Scanning for Polar devices...", flush=True)
    devices = await BleakScanner.discover(timeout=args.timeout)
    matches = [device for device in devices if (
        device.address.lower() == args.address.lower() if args.address else
        device.name == args.name if args.name else
        device.name and "polar" in device.name.lower()
    )]
    if not matches:
        raise RuntimeError("No matching device found. Wear/wake the sensor, check Bluetooth, and retry.")
    if len(matches) > 1:
        found = ", ".join(f"{d.name} ({d.address})" for d in matches)
        raise RuntimeError(f"Multiple devices found: {found}. Select one with --name or --address.")

    selected = matches[0]
    device = PolarDevice(selected)
    started = False
    recorder = None
    live_plot = None
    callback_error = None
    last_packet = time.monotonic()
    accepting = True
    output = args.output or Path("recordings") / (
        datetime.now().strftime("ecg_%Y%m%d_%H%M%S_%f.csv")
    )
    try:
        print(f"Connecting to {selected.name} ({selected.address})...", flush=True)
        await asyncio.wait_for(device.connect(), timeout=30)
        if args.plot:
            live_plot = LiveECGPlot(args.plot_window)
            live_plot.update()
        output.parent.mkdir(parents=True, exist_ok=True)
        # Exclusive creation protects previous experiment recordings.
        with output.open("x", newline="", encoding="utf-8") as file:
            recorder = ECGWriter(file, 130)

            def on_ecg(packet):
                nonlocal callback_error, last_packet
                if not accepting or callback_error is not None:
                    return
                try:
                    recorder.write(packet)
                    if live_plot is not None:
                        live_plot.append(packet)
                    if packet.data:
                        last_packet = time.monotonic()
                except Exception as exc:
                    callback_error = exc

            try:
                await asyncio.wait_for(device.start_ecg_stream(
                    ecg_callback=on_ecg, sample_rate=130, resolution=14,
                ), timeout=15)
                started = True
                start = time.monotonic()
                last_packet = start
                print(f"Recording 130 Hz / 14-bit ECG to {output.resolve()}", flush=True)
                print("Press Ctrl+C to stop.", flush=True)
                if live_plot is not None:
                    print("Close the plot window to stop recording as well.", flush=True)
                while True:
                    if callback_error is not None:
                        raise callback_error
                    now = time.monotonic()
                    if now - last_packet > args.no_data_timeout:
                        raise RuntimeError("No ECG samples received recently; recording stopped. Check sensor contact/connection.")
                    if args.duration is not None and now - start >= args.duration:
                        break
                    stop_file = getattr(args, "stop_file", None)
                    if stop_file is not None and stop_file.exists():
                        print("Stop requested; stopping.", flush=True)
                        break
                    if live_plot is not None and not live_plot.update():
                        print("Plot window closed; stopping recording.", flush=True)
                        break
                    await asyncio.sleep(0.1)
            finally:
                accepting = False
                if started:
                    try:
                        await asyncio.wait_for(device.stop_ecg_stream(), timeout=5)
                    except Exception as exc:
                        print(f"Could not stop stream cleanly: {exc}", file=sys.stderr)
    finally:
        accepting = False
        if live_plot is not None:
            live_plot.close()
        try:
            await asyncio.wait_for(device.disconnect(), timeout=5)
        except Exception as exc:
            print(f"Could not disconnect cleanly: {exc}", file=sys.stderr)
        if recorder is not None:
            print(f"Saved {recorder.samples} samples in {recorder.packets} packets to {output.resolve()}", flush=True)


def main():
    parser = argparse.ArgumentParser(description="Record Polar H10 ECG to CSV at 130 Hz, 14-bit.")
    selection = parser.add_mutually_exclusive_group()
    selection.add_argument("--name", help="Exact device name; otherwise auto-select a single Polar device")
    selection.add_argument("--address", help="Exact Bluetooth device address")
    parser.add_argument("--duration", type=float, help="Seconds to record; omit to record until Ctrl+C")
    parser.add_argument("--output", type=Path, help="CSV path; defaults to a timestamped file in recordings/")
    parser.add_argument("--timeout", type=float, default=10, help="Scan duration in seconds (default: 10)")
    parser.add_argument("--no-data-timeout", type=float, default=10, help="Stop after this many seconds without ECG (default: 10)")
    parser.add_argument("--plot", action="store_true", help="Show live ECG while saving CSV; close window to stop")
    parser.add_argument("--plot-window", type=float, default=10, help="Live plot window in seconds (default: 10)")
    parser.add_argument("--stop-file", type=Path, help="Stop cleanly when this file appears (used by the experimenter panel)")
    args = parser.parse_args()
    for name in ("duration", "timeout", "no_data_timeout", "plot_window"):
        value = getattr(args, name)
        if value is not None and (not 0 < value < float("inf")):
            parser.error(f"--{name.replace('_', '-')} must be a finite positive number")
    try:
        asyncio.run(record(args))
    except KeyboardInterrupt:
        print("Recording stopped.")
    except Exception as exc:
        print(f"Recording failed: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
