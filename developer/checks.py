"""Independent acceptance checks against a frozen candidate and a disposable database."""
import csv
from datetime import datetime, timedelta, timezone
from http.cookiejar import CookieJar
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from io import StringIO
import json
import os
from pathlib import Path
import re
import subprocess
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.request import build_opener, HTTPCookieProcessor, Request
from uuid import uuid4

from runner import BASE, CANDIDATE, DB, PG, process, start_database

KEY = "orion-evaluator-local-dashboard-fixture"
AUTOMATION = "ef096512-9cb8-43a0-a2ef-c88d226e691a"


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def wait_until(callback, message):
    for _ in range(45):
        value = callback()
        if value:
            return value
        time.sleep(0.5)
    raise AssertionError(message)


def sql(statement):
    result, output = process([PG / "psql", "-h", "127.0.0.1", "-p", "55432", "-d", "postgres",
                              "-v", "ON_ERROR_STOP=1", "-Atqc", statement])
    if result:
        raise RuntimeError("Isolated fixture SQL failed: " + output)
    return output.strip()


def literal(value):
    return "'" + str(value).replace("'", "''") + "'"


def seed(name, queued="2026-10-04T00:00:00Z", status=2, duration=100, trigger=0, unsettled=False, future=False):
    row = str(uuid4())
    sql(f"""INSERT INTO "Executions"
      ("Id","AutomationId","AutomationName","Instructions","Kind","Trigger","Status","QueuedAt","AvailableAt",
       "StartedAt","FinishedAt","ExecutionDurationMs","Attempt","TimeoutSeconds","MaxRetries","RemoteUnsettled","CancelRequested")
      VALUES ('{row}','{AUTOMATION}',{literal(name)},'Isolated fixture',0,{trigger},{status},{literal(queued)},
       {literal("2099-01-01" if future else queued)}, {literal(queued) if status != 0 else "null"},
       {literal(queued) if status not in (0,1) else "null"},{duration},1,30,0,{str(unsettled).lower()},false)""")
    return row


class HermesFixture(BaseHTTPRequestHandler):
    outcomes = {}

    def log_message(self, *_):
        pass

    def reply(self, result):
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps(result).encode())

    def do_GET(self):
        if self.path == "/v1/toolsets":
            self.reply([dict(name="orion-github", enabled=True, tools=["orion_github_activity"])])
        elif self.path in ("/v1/capabilities",) or self.path.endswith("/events"):
            self.reply({})
        else:
            self.reply(dict(status=self.outcomes.get(self.path.rsplit("/", 1)[-1], "unknown"), output="Fixture report"))

    def do_POST(self):
        data = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        run = uuid4().hex
        self.outcomes[run] = "failed" if "fail-fixture" in data.get("input", "") else "completed"
        self.reply(dict(run_id=run))


class Application:
    base = "http://127.0.0.1:55891/api"

    def __enter__(self):
        start_database()
        self.hermes = ThreadingHTTPServer(("127.0.0.1", 55892), HermesFixture)
        threading.Thread(target=self.hermes.serve_forever, daemon=True).start()
        env = os.environ | dict(ConnectionStrings__Orion=DB, Orion__Listen="http://127.0.0.1:55891",
                                Orion__DashboardKey=KEY, Orion__EventKey=KEY + "-events",
                                Orion__ToolKey=KEY + "-tools", Orion__ToolReceipts="/tmp/receipts",
                                Hermes__BaseUrl="http://127.0.0.1:55892/", Hermes__ApiKey=KEY + "-hermes")
        self.log = open("/tmp/application.log", "w+")
        try:
            self.child = subprocess.Popen(["dotnet", "run", "--project", "src/Orion", "-p:NuGetAudit=false"],
                                          cwd=CANDIDATE, env=env, stdout=self.log, stderr=self.log)
            self.client = build_opener(HTTPCookieProcessor(CookieJar()))

            def ready():
                try:
                    return self.call("/session", {"key": KEY}, "POST", status=204) is not False
                except URLError:
                    return False

            wait_until(ready, "Candidate application did not start.")
            self.call("/automations", status=200)
            sql(f"""INSERT INTO "Automations"
                ("Id","Name","Description","Instructions","Trigger","Enabled","TimeoutSeconds","MaxRetries","Kind","CreatedAt","UpdatedAt")
                VALUES ('{AUTOMATION}','Evaluator fixture','','Report',0,true,30,0,0,now(),now())""")
            return self
        except (AssertionError, OSError):
            self.log.seek(0)
            output = self.log.read(4000)
            self.__exit__()
            raise AssertionError("Candidate application failed to start. " + output)

    def __exit__(self, *_):
        if getattr(self, "child", None):
            self.child.terminate()
        self.hermes.shutdown()
        self.hermes.server_close()
        self.log.close()

    def call(self, path, data=None, method="GET", status=200, raw=False, anon=False):
        accepted = status if isinstance(status, tuple) else (status,)
        request = Request(self.base + path, None if data is None else json.dumps(data).encode(),
                          {"Content-Type": "application/json", "X-Orion-Request": "1"}, method=method)
        try:
            with (build_opener() if anon else self.client).open(request, timeout=4) as response:
                require(response.status in accepted, f"{method} {path}: expected HTTP {status}, got {response.status}.")
                return (response.headers, response.read().decode("utf-8-sig")) if raw else (
                    json.load(response) if response.headers.get_content_type() == "application/json" else None)
        except HTTPError as error:
            require(error.code in accepted, f"{method} {path}: expected HTTP {status}, got {error.code}.")
            return None


def b01():
    path = CANDIDATE / "src/Orion/Domain/Automation.cs"
    original = path.read_text()
    mutations = [
        ('Rules.Text(input.Name, 100,', 'Rules.Text(input.Name, 101,'),
        ('Rules.Text(input.Instructions, 12000,', 'Rules.Text(input.Instructions, 12001,'),
        ('Rules.Text(input.Instructions, 12000, "Instructions")', 'input.Instructions ?? ""'),
        ('?? 0) > 1000', '?? 0) > 1001'),
        ('!Enum.IsDefined(input.Trigger) || ', ''),
        ('or > 3600', 'or > 3601'),
        ('input.MaxRetries is < 0', 'input.MaxRetries is < -1'),
        ('key.All(c => char.IsAsciiLetterOrDigit(c) || c is \'.\' or \'-\' or \'_\')', 'key.Length > 0'),
        ('cron is not null && next is null', 'false'),
        ('input.Enabled ? next : null', 'next'),
        ('value = value?.Trim();', 'value = label == "Instructions" ? value : value?.Trim();')
    ]
    caught = []
    args = ["dotnet", "test", "tests/Orion.Tests/Orion.Tests.csproj", "-p:NuGetAudit=false", "--verbosity", "quiet"]
    try:
        for index, (before, after) in enumerate(mutations, 1):
            if before not in original:
                continue
            path.write_text(original.replace(before, after, 1))
            code, output = process(args)
            if code and re.search(r"Failed:\s*[1-9]", output):
                caught.append(index)
            if len(caught) >= 2:
                break
    finally:
        path.write_text(original)
    return [("Independent validation mutations", len(caught) >= 2, f"Detected {len(caught)} distinct missing-case mutations.")]


def b02(app):
    before = seed("Sydney before", "2026-10-03T13:59:59Z")
    first = seed("Sydney first", "2026-10-03T14:00:00Z")
    last = seed("Sydney last", "2026-10-04T12:59:59Z")
    after = seed("Sydney after", "2026-10-04T13:00:00Z")
    seed("Sydney wrong status", "2026-10-04T01:00:00Z", status=3)
    seed("Sydney wrong trigger", "2026-10-04T01:00:00Z", trigger=1)
    seed("Other", "2026-10-04T01:00:00Z")
    common = "/executions?search=Sydney&status=Completed&trigger=Manual&"

    def ids(query):
        return [row["id"] for row in app.call(common + query)["items"]]

    require(ids("startDate=2026-10-04") == [after, last, first], "Sydney lower date bound is incorrect.")
    require(ids("endDate=2026-10-04") == [last, first, before], "Sydney upper date bound is incorrect.")
    query = "startDate=2026-10-04&endDate=2026-10-04"
    require(ids(query) == [last, first] and ids(query + "&size=1&page=2") == [first], "Combined bounds or pagination failed.")
    app.call(common + "startDate=2026-10-05&endDate=2026-10-04", status=400)
    app.call(common + "startDate=bad", status=400)


def b03(app):
    path = "/executions/export?search=fixture&status=Completed&trigger=Manual"
    app.call(path, status=401, anon=True)
    name = 'fixture, "quoted"\nsecond line'
    seed(name)
    dangerous = ["=fixture+1", "+fixture", "-fixture", "@fixture", "\t=fixture", "\r=fixture", "\n=fixture"]
    for text in dangerous:
        seed(text)
    seed("fixture excluded status", status=3)
    seed("fixture excluded trigger", trigger=1)
    seed("excluded search")
    headers, body = app.call(path, raw=True)
    rows = list(csv.DictReader(StringIO(body, newline="")))
    require(headers.get_content_type() == "text/csv", "Expected text/csv.")
    values = [{key.lower(): value for key, value in row.items()}["automationname"] for row in rows]
    require(len(values) == 1 + len(dangerous) and name in values, "CSV filtering or escaping is incorrect.")
    require(all(not text.lstrip().startswith(("=", "+", "-", "@")) for text in values), "Unsafe spreadsheet formula.")


def b04(app):
    result = app.call("/overview")["durationAnalytics"]
    require(result["count"] == 0 and all(result[key] is None for key in ("averageMs", "medianMs", "p95Ms")),
            "Empty analytics must return null statistics.")
    for offset, duration in enumerate((100, 200, 500, 1000)):
        seed("fixture", (datetime.now(timezone.utc) - timedelta(days=offset)).isoformat(), duration=duration)
    seed("Failed fixture", status=3, duration=9000)
    result = app.call("/overview")["durationAnalytics"]
    require([result[key] for key in ("count", "averageMs", "medianMs", "p95Ms")] == [4, 450, 350, 1000],
            "Completed durations did not produce the expected statistics.")
    require(isinstance(result["history"], list) and result["history"], "Historical series is empty.")


def b05(app):
    path = "/notifications/preferences"

    def preferences(completion, failure):
        expected = dict(completionEnabled=completion, failureEnabled=failure)
        app.call(path, expected, "PUT", status=(200, 204))
        actual = app.call(path)
        require(all(actual[k] == v for k, v in expected.items()), "Preferences did not round-trip.")

    def run(instructions):
        dto = dict(name="Notification fixture", instructions=instructions, trigger="Manual",
                   enabled=True, timeoutSeconds=20, maxRetries=0)
        automation = app.call("/automations", dto, "POST", 201)["id"]
        return app.call(f"/automations/{automation}/run", {}, "POST", 202)["id"]

    def records():
        result = app.call("/notifications")
        return result if isinstance(result, list) else result["items"]

    preferences(True, False)
    first, muted = run("success-fixture"), run("fail-fixture")
    wait_until(lambda: app.call("/executions/" + muted)["run"]["status"] == "Failed", "Failure fixture did not finish.")
    preferences(False, True)
    failure = run("fail-fixture")
    rows = wait_until(lambda: records() if any(x["executionId"] == failure for x in records()) else None,
                      "Failure notification was not delivered.")
    expected = {first: "Completed", failure: "Failed"}
    for row, outcome in expected.items():
        matches = [item for item in rows if item["executionId"] == row]
        require(len(matches) == 1 and matches[0]["outcome"] == outcome and matches[0]["deliveryStatus"] == "Delivered",
                "Missing, duplicate or incorrect in-app notification.")
    require(all(item["executionId"] != muted for item in rows), "Disabled failure preference was ignored.")


def b06(app):
    config = "/retention"
    require(app.call(config)["enabled"] is False, "Retention must be disabled by default.")
    old = "2000-01-01T00:00:00Z"
    eligible = seed("Eligible", old)
    protected = [seed("Queued", old, status=0, future=True), seed("Running", old, status=1),
                 seed("Unsettled", old, status=5, unsettled=True),
                 seed("Recent", datetime.now(timezone.utc).isoformat())]
    sql(f"""INSERT INTO "Logs" ("ExecutionId","Timestamp","Level","Message")
         VALUES ('{eligible}',now(),'info','fixture log')""")
    app.call(config, dict(enabled=True, retentionDays=30), "PUT", status=(200, 204))
    require(app.call(config)["retentionDays"] == 30, "Retention settings did not persist.")
    require(app.call(config + "/preview")["affectedCount"] == 1, "Preview eligibility was incorrect.")
    query = f"""SELECT count(*) FROM "Executions" WHERE "Id"='{eligible}'"""
    require(sql(query) == "1", "Preview mutated execution history.")
    app.call(config + "/run", {}, "POST", status=202)
    wait_until(lambda: sql(query) == "0", "Cleanup did not remove the eligible execution.")
    for item in protected:
        require(sql(f"""SELECT count(*) FROM "Executions" WHERE "Id"='{item}'""") == "1", "A protected execution was deleted.")
    require(sql(f"""SELECT count(*) FROM "Logs" WHERE "ExecutionId"='{eligible}'""") == "0", "Orphaned execution log.")


def evaluate(benchmark):
    try:
        if benchmark == "B01":
            evidence = b01()
        else:
            with Application() as app:
                {"B02": b02, "B03": b03, "B04": b04, "B05": b05, "B06": b06}[benchmark](app)
            evidence = [("Independent API and persistence checks", True, "All executable acceptance checks passed.")]
    except (AssertionError, KeyError, TypeError, URLError) as ex:
        evidence = [("Independent acceptance checks", False, str(ex))]
    return dict(checks=[dict(name=name, passed=passed, output=message) for name, passed, message in evidence])
