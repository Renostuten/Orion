"""Expose ORION's fixed GitHub CLI lookup to the isolated Hermes profile."""

import json
import os
import subprocess


def _lookup(args, **kwargs):
    ticket = args.get("period_ticket")
    if not isinstance(ticket, str) or len(ticket) > 160:
        return json.dumps({"error": "A valid ORION report ticket is required."})

    try:
        result = subprocess.run(
            [
                os.environ["ORION_TOOL_DOTNET"],
                os.environ["ORION_TOOL_DLL"],
                "github-tool",
                os.environ["ORION_TOOL_GH"],
            ],
            input=ticket + "\n",
            capture_output=True,
            encoding="utf-8",
            timeout=55,
            check=True,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        return result.stdout.strip()
    except (KeyError, OSError, subprocess.SubprocessError):
        return json.dumps({"error": "The ORION GitHub lookup could not start or finish."})


def register(ctx):
    ctx.register_tool(
        name="orion_github_activity",
        toolset="orion-github",
        schema={
            "name": "orion_github_activity",
            "description": "Look up your indexed GitHub commits for the calendar month in an ORION report ticket.",
            "parameters": {
                "type": "object",
                "properties": {"period_ticket": {"type": "string"}},
                "required": ["period_ticket"],
                "additionalProperties": False,
            },
        },
        handler=_lookup,
    )
