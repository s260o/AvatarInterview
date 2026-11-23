import asyncio
import csv
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, patch

import matplotlib
matplotlib.use("Agg")

from record_ecg import LiveECGPlot, record


class LivePlotTests(unittest.TestCase):
    def make_plot(self):
        # Exercise real plotting code without opening a desktop window.
        with patch("matplotlib.use"):
            plot = LiveECGPlot(window=1)
        self.addCleanup(plot.close)
        return plot

    def test_buffer_rolls_and_window_close_is_detected(self):
        plot = self.make_plot()
        plot.append(SimpleNamespace(data=list(range(390))))
        self.assertEqual(len(plot.values), 131)
        self.assertEqual(plot.values[-1], 389)
        self.assertEqual(plot.samples, 390)
        self.assertTrue(plot.update())
        self.assertAlmostEqual(plot.ax.get_xlim()[1], 389 / 130)
        self.assertEqual(len(plot.line.get_ydata()), 131)
        plot.close()
        self.assertFalse(plot.update())

    def test_recording_saves_all_samples_with_or_without_plot(self):
        for enabled in (False, True):
            with self.subTest(plot=enabled), TemporaryDirectory() as folder:
                output = Path(folder) / "recording.csv"
                args = SimpleNamespace(
                    name="Polar Test", address=None, timeout=1,
                    duration=0.01, no_data_timeout=10, output=output,
                    plot=enabled, plot_window=1,
                )
                device = SimpleNamespace(name="Polar Test", address="00:11")
                client = SimpleNamespace(
                    connect=AsyncMock(), disconnect=AsyncMock(),
                    stop_ecg_stream=AsyncMock(),
                )

                async def start(ecg_callback, sample_rate, resolution):
                    self.assertEqual((sample_rate, resolution), (130, 14))
                    ecg_callback(SimpleNamespace(timestamp=123, data=list(range(390))))

                client.start_ecg_stream = AsyncMock(side_effect=start)
                with patch("record_ecg.BleakScanner.discover", new=AsyncMock(return_value=[device])), \
                        patch("record_ecg.PolarDevice", return_value=client), \
                        patch("matplotlib.use"):
                    asyncio.run(record(args))
                with output.open(newline="", encoding="utf-8") as file:
                    rows = list(csv.DictReader(file))
                self.assertEqual(len(rows), 390)
                self.assertEqual(rows[-1]["ecg_uv"], "389")
                client.stop_ecg_stream.assert_awaited_once()
                client.disconnect.assert_awaited_once()


class StopFileTests(unittest.TestCase):
    def test_stop_file_ends_recording_cleanly(self):
        with TemporaryDirectory() as folder:
            output = Path(folder) / "recording.csv"
            stop = Path(folder) / "recording.stop"
            args = SimpleNamespace(
                name="Polar Test", address=None, timeout=1,
                duration=None, no_data_timeout=10, output=output,
                plot=False, plot_window=1, stop_file=stop,
            )
            device = SimpleNamespace(name="Polar Test", address="00:11")
            client = SimpleNamespace(
                connect=AsyncMock(), disconnect=AsyncMock(), stop_ecg_stream=AsyncMock(),
            )

            async def start(ecg_callback, sample_rate, resolution):
                ecg_callback(SimpleNamespace(timestamp=1, data=[1, 2, 3]))
                stop.touch()  # the panel asks to stop while samples are flowing

            client.start_ecg_stream = AsyncMock(side_effect=start)
            with patch("record_ecg.BleakScanner.discover", new=AsyncMock(return_value=[device])), \
                    patch("record_ecg.PolarDevice", return_value=client):
                asyncio.run(asyncio.wait_for(record(args), timeout=5))
            with output.open(newline="", encoding="utf-8") as file:
                self.assertEqual(len(list(csv.DictReader(file))), 3)
            client.stop_ecg_stream.assert_awaited_once()
            client.disconnect.assert_awaited_once()


if __name__ == "__main__":
    unittest.main()
