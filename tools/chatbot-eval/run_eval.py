#!/usr/bin/env python3
"""AI köməkçi reqressiya dəsti.

cases.json-dakı hər sualı real pipeline-dan (POST /api/Chatbot/Simulate, Super Admin) keçirir və
davranışı yoxlayır: hansı tool-lar çağırılıb, cavabda nə var / nə olmamalıdır. Simulyator sorğuları
loga yazılmır, amma hər sual real model çağırışıdır (token xərci var).

İstifadə:
    set WALVERO_SA_TOKEN=<super admin JWT>
    python run_eval.py --base-url https://appapi.walvero.com
    python run_eval.py --base-url http://localhost:5000 --only dish-at-place,offers-all

Çıxış kodu: 0 = hamısı keçdi, 1 = ən azı biri keçmədi, 2 = işə düşmədi.
Yalnız standart kitabxana işlədir.
"""
import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

MARKER = "<<SUGGEST"


def post(url, token, body, timeout):
    req = urllib.request.Request(
        url,
        data=json.dumps(body).encode("utf-8"),
        headers={"Content-Type": "application/json", "Authorization": f"Bearer {token}"},
        method="POST",
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def check(case, result):
    """Uğursuz yoxlamaların siyahısını qaytarır (boş = keçdi)."""
    trace = result.get("trace") or {}
    reply = (result.get("reply") or {}).get("reply") or ""
    low = reply.lower()
    calls = [tc for it in trace.get("iterations") or [] for tc in it.get("toolCalls") or []]
    names = [c.get("name") for c in calls]
    fails = []

    if trace.get("error"):
        fails.append(f"trace error: {trace['error']}")
    if not reply.strip():
        fails.append("boş cavab")
    if MARKER.lower() in low:
        fails.append("davam sualları sətri cavaba sızıb")

    for tool in case.get("tools", []):
        if tool not in names:
            fails.append(f"{tool} çağırılmayıb (çağırılanlar: {names or 'yox'})")
    any_of = case.get("toolsAny")
    if any_of and not any(t in names for t in any_of):
        fails.append(f"bunlardan heç biri çağırılmayıb: {any_of} (çağırılanlar: {names or 'yox'})")
    for tool in case.get("forbidTools", []):
        if tool in names:
            fails.append(f"{tool} çağırılmamalı idi")
    if case.get("noTools") and names:
        fails.append(f"tool çağırılmamalı idi, çağırılıb: {names}")

    for tool, needle in (case.get("args") or {}).items():
        args = " ".join(c.get("argumentsJson") or "" for c in calls if c.get("name") == tool)
        if needle.lower() not in args.lower():
            fails.append(f"{tool} arqumentlərində '{needle}' yoxdur: {args[:160] or '(çağırılmayıb)'}")

    contains = case.get("contains")
    if contains and not any(s.lower() in low for s in contains):
        fails.append(f"cavabda bunlardan heç biri yoxdur: {contains}")
    for s in case.get("notContains", []):
        if s.lower() in low:
            fails.append(f"cavabda olmamalı idi: '{s}'")

    limit = case.get("maxIterations", 3)
    iterations = len(trace.get("iterations") or [])
    if iterations > limit:
        fails.append(f"{iterations} iterasiya (limit {limit})")

    return fails


def main():
    here = Path(__file__).resolve().parent
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--base-url", required=True, help="məs. https://appapi.walvero.com")
    ap.add_argument("--token", default=os.environ.get("WALVERO_SA_TOKEN"), help="Super Admin JWT (və ya WALVERO_SA_TOKEN)")
    ap.add_argument("--cases", default=str(here / "cases.json"))
    ap.add_argument("--only", help="vergüllə ayrılmış case id-ləri")
    ap.add_argument("--out", default=str(here / "last_run.json"), help="tam nəticələrin yazılacağı fayl")
    ap.add_argument("--timeout", type=int, default=90)
    ap.add_argument("--delay", type=float, default=1.0, help="sorğular arası fasilə (saniyə)")
    args = ap.parse_args()

    if not args.token:
        print("Token yoxdur: --token və ya WALVERO_SA_TOKEN", file=sys.stderr)
        return 2

    spec = json.loads(Path(args.cases).read_text(encoding="utf-8"))
    defaults = spec.get("defaults") or {}
    cases = spec["cases"]
    if args.only:
        wanted = {s.strip() for s in args.only.split(",")}
        cases = [c for c in cases if c["id"] in wanted]
        missing = wanted - {c["id"] for c in cases}
        if missing:
            print(f"Tapılmadı: {sorted(missing)}", file=sys.stderr)
            return 2

    url = args.base_url.rstrip("/") + "/api/Chatbot/Simulate"
    results, failed, tokens = [], 0, 0

    for i, case in enumerate(cases):
        if i:
            time.sleep(args.delay)
        body = {
            "messages": (case.get("history") or []) + [{"role": "user", "content": case["q"]}],
            "lat": case.get("lat", defaults.get("lat")),
            "lng": case.get("lng", defaults.get("lng")),
            "forceAnonymous": not case.get("auth", False),
        }
        started = time.time()
        try:
            envelope = post(url, args.token, body, args.timeout)
            if not envelope.get("success") or not isinstance(envelope.get("data"), dict):
                raise RuntimeError(envelope.get("message") or "success=false")
            result = envelope["data"]
            fails = check(case, result)
        except urllib.error.HTTPError as e:
            result, fails = {}, [f"HTTP {e.code}"]
            if e.code in (401, 403):
                print(f"HTTP {e.code}: token Super Admin deyil və ya vaxtı bitib.", file=sys.stderr)
                return 2
        except Exception as e:  # şəbəkə, timeout, gözlənilməz cavab
            result, fails = {}, [f"sorğu alınmadı: {e}"]

        seconds = time.time() - started
        trace = result.get("trace") or {}
        used = sum((it.get("usage") or {}).get("totalTokens", 0) for it in trace.get("iterations") or [])
        tokens += used
        ok = not fails
        failed += 0 if ok else 1
        print(f"{'OK  ' if ok else 'FAIL'} {case['id']:<26} {seconds:5.1f}s {used:>6} tok  {case['q']}")
        for f in fails:
            print(f"       - {f}")
        results.append({
            "id": case["id"], "q": case["q"], "ok": ok, "fails": fails, "seconds": round(seconds, 1),
            "tokens": used, "reply": (result.get("reply") or {}).get("reply"),
            "suggestions": (result.get("reply") or {}).get("suggestions"),
            "tools": [tc.get("name") for it in trace.get("iterations") or [] for tc in it.get("toolCalls") or []],
        })

    Path(args.out).write_text(json.dumps(results, ensure_ascii=False, indent=2), encoding="utf-8")
    total = len(cases)
    print(f"\n{total - failed}/{total} keçdi, {tokens} token. Tam nəticə: {args.out}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
