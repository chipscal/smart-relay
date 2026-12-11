import re
from time import monotonic

import pytest
from pytest_embedded import Dut

BOOT_TIMEOUT_SECONDS = 15
APPLICATION_STARTED = rb"MAIN: The system is little endian: true"
IO_READY = rb"plugins::startup: I/O service (?:intialized|initialized)\.\.\."
BLE_ADVERTISING = rb"gap: BLE Wi-Fi setup advertising started \(interval: [1-9][0-9]* ms\)"
BOOT_FAILURE = (
    rb"Guru Meditation Error|ESP_ERROR_CHECK failed|assert failed|abort\(\) was called|"
    rb"Rebooting\.\.\.|gap: (?:BLE reset|Cannot configure BLE identity|"
    rb"Cannot set BLE advertising data|Cannot set scan response|Cannot start BLE advertising)"
)


def expect_boot_checkpoint(
    dut: Dut, checkpoint: bytes, failures: bytes, deadline: float
) -> None:
    pattern = re.compile(rb"(?P<ready>" + checkpoint + rb")|(?P<failure>" + failures + rb")")
    match = dut.expect(pattern, timeout=max(0.0, deadline - monotonic()))
    if failure := match.group("failure"):
        pytest.fail(
            f"Boot failed before {checkpoint.decode('ascii')}: {failure.decode('ascii')}",
            pytrace=False,
        )


def test_smart_relay_boots_and_starts_ble_advertising(dut: Dut) -> None:
    # The esp serial fixture resets the already flashed board and buffers its output.
    deadline = monotonic() + BOOT_TIMEOUT_SECONDS
    expect_boot_checkpoint(dut, APPLICATION_STARTED, BOOT_FAILURE, deadline)

    # Require both checkpoints in the same boot, even if a later boot succeeds.
    failures = BOOT_FAILURE + rb"|" + APPLICATION_STARTED
    expect_boot_checkpoint(dut, IO_READY, failures, deadline)
    expect_boot_checkpoint(dut, BLE_ADVERTISING, failures, deadline)
