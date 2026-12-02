# SPDX-License-Identifier: MPL-2.0
"""Local end-to-end scenarios run by `vps-sim run <scenario>` (#366)."""

from .framework import Blocked, Scenario, ScenarioResult, Step, StepFailed, run_scenario  # noqa: F401


def registry():
    """Scenario name -> module with `NAME`, `build() -> Scenario` and a `State` class. Imported lazily.

    A module may also declare `OPTIONS` (for example `("previous_source",)`) for extra `vps-sim run` inputs."""
    from . import backup_restore, seed_deploy, upgrade_rollback, workspace_lifecycle
    return {module.NAME: module for module in (seed_deploy, upgrade_rollback, backup_restore, workspace_lifecycle)}
