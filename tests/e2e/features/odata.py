"""Cross-cutting Microsoft Graph protocol behaviour (OData v4 as Graph implements it), exercised on seeded and freshly
created resources: query options, advanced directory queries, paging, $count, $search, $expand, error envelopes,
JSON batching, service roots, delta queries, type annotations and ETag concurrency.

Expectations follow learn.microsoft.com: graph/query-parameters, graph/aad-advanced-queries (ConsistencyLevel rules and
their documented error bodies), graph/paging, graph/json-batching, graph/delta-query-overview, graph/errors.
"""
import json
import uuid

from harness import ENGINEERS_GROUP, GRAPH, GRAPH_BETA, USERS

NAME = "odata"
TITLE = "Graph protocol: query options, paging, $count/$search, $expand, errors, $batch, delta, annotations, ETags"

EVENTUAL = {"ConsistencyLevel": "eventual"}
SEEDED = {uid for uid, _ in USERS.values()}


def ids(items):
    return [i.get("id") for i in items]


def run(ctx):
    t = ctx.transport
    megan_id = USERS["megan"][0]
    g = ctx.user("megan", ["User.Read.All", "User.ReadWrite.All", "Directory.Read.All", "Group.Read.All", "Mail.ReadWrite", "Tasks.ReadWrite",
                           "Application.ReadWrite.All"])

    # ------------------------------------------------------------------ authentication edge (documented simulator setting)
    anon = ctx.anonymous().get("/me?$select=id,userPrincipalName")
    ctx.expect(anon, 401, "no Authorization header -> 401 InvalidAuthenticationToken 'Access token is empty.' with the Bearer challenge",
               lambda r: r.error.get("code") == "InvalidAuthenticationToken" and r.error.get("message") == "Access token is empty."
               and r.headers.get("www-authenticate", "").startswith("Bearer ") and "authorization_uri=" in r.headers.get("www-authenticate", ""))
    ctx.expect(ctx.anonymous().get("/noSuchResource"), 401, "no Authorization header on a path Graph does not have -> 401 as well (not 400)")
    ctx.expect(ctx.anonymous().post("/$batch", {"requests": [{"id": "1", "method": "GET", "url": "/me"}]}), 401,
               "no Authorization header on $batch -> 401 for the batch itself", lambda r: r.error.get("code") == "InvalidAuthenticationToken")
    bad = t.request("GET", f"{GRAPH}/me", {"Authorization": "Bearer not.a.jwt", "Accept": "application/json"})
    ctx.expect(bad, 401, "garbage bearer -> 401 InvalidAuthenticationToken with the Graph error envelope",
               lambda r: r.error.get("code") == "InvalidAuthenticationToken" and r.error.get("message")
               and r.error.get("innerError", {}).get("request-id"))

    # ------------------------------------------------------------------ $select
    users_all = g.get("/users")
    everyone = users_all.value
    sel = g.get("/users?$select=displayName,mail")
    ctx.expect(sel, 200, "$select on a collection: only the selected properties plus id; @odata.context lists them",
               lambda r: r.get("@odata.context") == f"{GRAPH}/$metadata#users(displayName,mail)" and r.value
               and all(set(u) <= {"id", "displayName", "mail"} and "id" in u for u in r.value))
    me_sel = g.get("/me?$select=displayName,jobTitle")
    ctx.expect(me_sel, 200, "$select on an entity: context users(displayName,jobTitle)/$entity, id always included",
               lambda r: r.get("@odata.context") == f"{GRAPH}/$metadata#users(displayName,jobTitle)/$entity"
               and set(k for k in r.json if not k.startswith("@")) == {"id", "displayName", "jobTitle"})
    ctx.expect(g.get("/users?$select=displayName,noSuchProperty"), 400,
               "$select with an unknown property -> 400 (Could not find a property named 'noSuchProperty' on type 'microsoft.graph.user')",
               lambda r: "noSuchProperty" in r.error.get("message", ""))

    # ------------------------------------------------------------------ $filter operators
    def names(r):
        return sorted(u.get("displayName") for u in r.value if u.get("id") in SEEDED)

    ctx.expect(g.get("/users?$filter=department eq 'Marketing'&$select=displayName"), 200, "$filter eq",
               lambda r: names(r) == ["Alex Wilber", "Megan Bowen"])
    ctx.expect(g.get("/users?$filter=startswith(displayName,'A')&$select=displayName"), 200, "$filter startswith()",
               lambda r: names(r) == ["Adele Vance", "Alex Wilber"])
    ctx.expect(g.get("/users?$filter=department eq 'Retail' or department eq 'HR'&$select=displayName"), 200, "$filter or",
               lambda r: names(r) == ["Adele Vance", "Diego Siciliani", "Lynne Robbins"])
    ctx.expect(g.get("/users?$filter=department eq 'Marketing' and startswith(givenName,'M')&$select=displayName"), 200, "$filter and",
               lambda r: names(r) == ["Megan Bowen"])
    ctx.expect(g.get("/users?$filter=department ne 'Marketing'&$count=true&$select=displayName", headers=EVENTUAL), 200,
               "$filter ne (advanced query: ConsistencyLevel + $count=true) with @odata.count",
               lambda r: names(r) == ["Adele Vance", "Diego Siciliani", "Lee Gu", "Lynne Robbins"] and r.get("@odata.count") == len(r.value))
    ctx.expect(g.get("/users?$filter=not(startswith(displayName,'A'))&$count=true&$select=displayName", headers=EVENTUAL), 200,
               "$filter not() (advanced query)", lambda r: names(r) == ["Diego Siciliani", "Lee Gu", "Lynne Robbins", "Megan Bowen"])
    ctx.expect(g.get("/users?$filter=endswith(mail,'@contoso.com')&$count=true&$select=mail", headers=EVENTUAL), 200,
               "$filter endsWith() with the advanced query parameters", lambda r: SEEDED <= set(ids(r.value)))
    ctx.expect(g.get("/users?$filter=endswith(mail,'@contoso.com')&$select=mail"), 400,
               "endsWith() without ConsistencyLevel/$count -> 400 Request_UnsupportedQuery (documented)",
               lambda r: r.error.get("code") == "Request_UnsupportedQuery")
    ctx.expect(g.get("/users?$filter=businessPhones/any(p:p eq '%2B1 425 555 0109')&$count=true&$select=displayName", headers=EVENTUAL), 200,
               "$filter any() lambda over a string collection", lambda r: SEEDED <= set(ids(r.value)))
    ctx.expect(g.get("/users?$filter=businessPhones/any(p:p eq 'no-such-phone')&$count=true&$select=displayName", headers=EVENTUAL), 200,
               "any() with no matching element -> empty", lambda r: r.value == [] and r.get("@odata.count") == 0)
    ctx.expect(g.get("/users?$filter=noSuchProperty eq 'x'"), 400,
               "$filter on an unknown property -> 400 (Could not find a property named 'noSuchProperty')",
               lambda r: "noSuchProperty" in r.error.get("message", ""))
    ctx.expect(g.get("/users?$filter=displayName eq"), 400, "syntactically invalid $filter -> 400")

    # ------------------------------------------------------------------ $orderby, $top, $skip, paging
    ordered = g.get("/users?$orderby=department desc,displayName asc&$select=displayName,department")
    seeded_rows = [u for u in ordered.value if u.get("id") in SEEDED]
    expected = sorted(sorted(seeded_rows, key=lambda u: u.get("displayName") or ""),
                      key=lambda u: (u.get("department") is not None, u.get("department") or ""), reverse=True)
    ctx.expect(ordered, 200, "$orderby with two keys (department desc, displayName asc)",
               lambda r: [u["displayName"] for u in seeded_rows] == [u["displayName"] for u in expected] and len(seeded_rows) == len(SEEDED))
    desc = g.get("/users?$orderby=displayName desc&$select=displayName")
    ctx.expect(desc, 200, "$orderby desc reverses the order",
               lambda r: [u.get("displayName") for u in r.value] == sorted((u.get("displayName") for u in r.value), reverse=True))
    top = g.get("/users?$orderby=displayName&$top=2&$select=displayName")
    ctx.expect(top, 200, "$top=2 -> 2 items and an @odata.nextLink on the same service root",
               lambda r: len(r.value) == 2 and str(r.get("@odata.nextLink", "")).startswith(f"{GRAPH}/users"))
    all_sorted = [u.get("id") for u in g.get("/users?$orderby=displayName&$select=displayName").value]
    ctx.expect(g.get("/users?$orderby=displayName&$skip=2&$top=2&$select=displayName"), 200, "$skip=2&$top=2 -> items 3..4 of the order",
               lambda r: ids(r.value) == all_sorted[2:4])
    last, paged = g.all("/users?$top=2&$select=displayName")
    ctx.check("server-driven paging: following @odata.nextLink yields every user exactly once",
              last is not None and last.status == 200 and len(paged) == len(set(ids(paged))) and set(ids(paged)) == set(ids(everyone)),
              f"{len(paged)} paged vs {len(everyone)}")
    second = g.get(top.get("@odata.nextLink") or "/users")
    ctx.expect(second, 200, "the nextLink keeps $select (page 2 rows are still projected)",
               lambda r: r.value and all(set(u) <= {"id", "displayName"} for u in r.value))
    ctx.expect(g.get("/users?$top=abc"), 400, "invalid $top value -> 400")

    # ------------------------------------------------------------------ $count
    ctx.expect(g.get("/users?$count=true&$top=1&$select=id", headers=EVENTUAL), 200, "$count=true + ConsistencyLevel: @odata.count = total, not page size",
               lambda r: r.get("@odata.count") == len(everyone) and len(r.value) == 1)
    cnt = g.get("/users/$count", headers=EVENTUAL)
    ctx.expect(cnt, 200, "/users/$count + ConsistencyLevel -> text/plain integer",
               lambda r: r.headers.get("content-type", "").startswith("text/plain") and r.text.strip() == str(len(everyone)))
    ctx.expect(g.get("/users/$count"), 400, "/users/$count without ConsistencyLevel -> 400 Request_BadRequest '$count is not currently supported.' (documented)",
               lambda r: r.error.get("code") == "Request_BadRequest")
    ctx.expect(g.get("/users?$count=true&$select=id"), 200, "?$count=true on directory objects without ConsistencyLevel is silently ignored (no @odata.count, documented)",
               lambda r: "@odata.count" not in r.json)

    # ------------------------------------------------------------------ $search
    ctx.expect(g.get('/users?$search="displayName:Adele"&$select=displayName', headers=EVENTUAL), 200, "$search on users with ConsistencyLevel",
               lambda r: [u.get("displayName") for u in r.value] == ["Adele Vance"])
    ctx.expect(g.get('/users?$search="displayName:Adele"&$select=displayName'), 400,
               "$search on directory objects without ConsistencyLevel -> 400 Request_UnsupportedQuery (documented)",
               lambda r: r.error.get("code") == "Request_UnsupportedQuery")

    # ------------------------------------------------------------------ own mail folder: messages for $search/$expand/$count/delta
    folder = g.post("/me/mailFolders", {"displayName": f"odata-{ctx.marker}"})
    ctx.expect(folder, 201, "create a scratch mail folder (fixture)")
    fid = folder.get("id")
    msgs = []
    for word in ("alpha", "bravo", "charlie"):
        created = g.post(f"/me/mailFolders/{fid}/messages", {"subject": f"odata {word} {ctx.marker}", "body": {"contentType": "text", "content": f"{word} body"},
                                                          "toRecipients": [{"emailAddress": {"address": "adele@contoso.com"}}]})
        msgs.append(created.get("id"))
    ctx.check("three messages created in the folder (fixture)", all(msgs), msgs)
    ctx.expect(g.get(f'/me/mailFolders/{fid}/messages?$search="alpha"&$select=subject'), 200, "$search on messages (no ConsistencyLevel needed for Outlook)",
               lambda r: ids(r.value) == [msgs[0]])
    ctx.expect(g.get(f"/me/mailFolders/{fid}/messages/$count"), 200, "messages/$count -> text/plain 3",
               lambda r: r.text.strip() == "3")
    att = g.post(f"/me/messages/{msgs[0]}/attachments", {"@odata.type": "#microsoft.graph.fileAttachment", "name": "notes.txt",
                                                       "contentType": "text/plain", "contentBytes": "aGVsbG8="})
    ctx.expect(att, 201, "derived type: creating a fileAttachment echoes @odata.type #microsoft.graph.fileAttachment",
               lambda r: r.get("@odata.type") == "#microsoft.graph.fileAttachment")
    ctx.expect(g.get(f"/me/messages/{msgs[0]}/attachments"), 200, "derived type: attachments list items carry @odata.type",
               lambda r: [a.get("@odata.type") for a in r.value] == ["#microsoft.graph.fileAttachment"])

    # ------------------------------------------------------------------ $expand
    ctx.expect(g.get(f"/me/messages/{msgs[0]}?$select=subject&$expand=attachments"), 200, "$expand=attachments inlines the navigation",
               lambda r: [a.get("name") for a in r.get("attachments") or []] == ["notes.txt"])
    nested = g.get(f"/me/messages/{msgs[0]}?$select=subject&$expand=attachments($select=name)")
    ctx.expect(nested, 200, "nested $select inside $expand projects the expanded items (name + id + annotations only)",
               lambda r: (r.get("attachments") or [{}])[0].get("name") == "notes.txt"
               and all(k in ("id", "name") or k.startswith("@") for a in r.get("attachments") for k in a))
    ctx.check("expanded derived-type items carry @odata.type", all(a.get("@odata.type") == "#microsoft.graph.fileAttachment"
                                                                   for a in nested.get("attachments") or [{}]), nested)
    ctx.expect(g.get("/users/adele@contoso.com?$select=displayName&$expand=manager($select=displayName)"), 200,
               "$expand=manager($select=displayName) on a user (documented)", lambda r: (r.get("manager") or {}).get("displayName") == "Megan Bowen")
    ctx.expect(g.get("/me?$expand=noSuchNavigation"), 400, "$expand of an unknown navigation property -> 400")

    # ------------------------------------------------------------------ errors and diagnostics headers
    ctx.expect(g.get("/users?$foo=1"), 400, "unknown $-query option -> 400 naming it", lambda r: "$foo" in r.error.get("message", "") and r.error.get("code"))
    nf = g.get(f"/users/{uuid.uuid4()}", headers={"client-request-id": f"crid-{ctx.marker}"})
    inner = nf.error.get("innerError") or {}
    ctx.expect(nf, 404, "unknown user -> 404 with innerError {date, request-id, client-request-id echoed}",
               lambda r: r.error.get("message") and inner.get("date") and inner.get("request-id") == r.headers.get("request-id")
               and inner.get("client-request-id") == f"crid-{ctx.marker}" and r.headers.get("client-request-id") == f"crid-{ctx.marker}")
    ctx.check("unknown user error.code is Request_ResourceNotFound (directory workload)", nf.error.get("code") == "Request_ResourceNotFound", nf)
    ok = g.get("/me?$select=id", headers={"client-request-id": f"ok-{ctx.marker}"})
    ctx.expect(ok, 200, "success responses echo client-request-id and carry request-id, OData-Version 4.0, odata.metadata=minimal",
               lambda r: r.headers.get("client-request-id") == f"ok-{ctx.marker}" and r.headers.get("request-id")
               and r.headers.get("odata-version") == "4.0" and "odata.metadata=minimal" in r.headers.get("content-type", ""))
    ctx.expect(g.get("/noSuchResource"), 400, "unknown path segment -> 400 BadRequest \"Resource not found for the segment 'noSuchResource'.\"",
               lambda r: r.error.get("code") == "BadRequest" and r.error.get("message") == "Resource not found for the segment 'noSuchResource'."
               and r.error.get("innerError", {}).get("request-id"))
    ctx.expect(g.get(f"/users/{megan_id}/noSuchNavigation"), 400, "unknown segment below an entity -> 400 BadRequest naming it",
               lambda r: r.error.get("code") == "BadRequest" and "'noSuchNavigation'" in r.error.get("message", ""))
    ctx.expect(g.call("PATCH", "/users", body={"displayName": "x"}), 405,
               "method not allowed on a collection (PATCH /users) -> 405 'Specified HTTP method is not allowed for the request target.'")
    ctx.expect(g.call("MERGE", "/me"), 405, "unsupported HTTP verb -> 405", lambda r: r.error.get("code"))
    ctx.expect(g.post(f"/me/mailFolders/{fid}/messages", raw=b"", content_type="application/json"), 400,
               "POST without a body -> 400 'Empty Payload. JSON content expected.'", lambda r: "Empty Payload" in r.error.get("message", ""))
    ctx.expect(g.post(f"/me/mailFolders/{fid}/messages", raw=b"{not json", content_type="application/json"), 400,
               "malformed JSON body -> 400")

    # ------------------------------------------------------------------ v1.0 vs beta
    beta = g.get(f"{GRAPH_BETA}/me?$select=displayName")
    ctx.expect(beta, 200, "beta service root: same entity, context under /beta",
               lambda r: r.get("id") == megan_id and r.get("@odata.context", "").startswith(f"{GRAPH_BETA}/$metadata#"))
    ctx.expect(g.get("https://graph.microsoft.com/v2.0/me"), 400, "unknown version segment -> 400 'Invalid version'",
               lambda r: "version" in r.error.get("message", "").lower())

    # ------------------------------------------------------------------ JSON batching
    batch = g.post("/$batch", {"requests": [
        {"id": "1", "method": "GET", "url": "/me?$select=displayName"},
        {"id": "2", "method": "GET", "url": f"/users/{uuid.uuid4()}"},
        {"id": "3", "method": "GET", "url": "/users?$select=id", "dependsOn": ["2"]},
        {"id": "4", "method": "GET", "url": "/users/$count", "headers": {"ConsistencyLevel": "eventual"}},
        {"id": "5", "method": "POST", "url": f"/me/mailFolders/{fid}/messages", "headers": {"Content-Type": "application/json"},
         "body": {"subject": f"odata batch {ctx.marker}", "body": {"contentType": "text", "content": "via batch"}}},
        {"id": "6", "method": "PATCH", "url": f"/me/mailFolders/{fid}", "dependsOn": ["5"], "headers": {"Content-Type": "application/json"},
         "body": {"displayName": f"odata-{ctx.marker}-renamed"}},
    ]})
    by_id = {x.get("id"): x for x in batch.get("responses") or []}
    ctx.expect(batch, 200, "$batch: 200 with one response per request id", lambda r: set(by_id) == {"1", "2", "3", "4", "5", "6"})
    ctx.check("$batch mixed statuses: 200 / 404 / 201 / 200", [by_id.get(i, {}).get("status") for i in "1245"] == [200, 404, 200, 201], by_id)
    ctx.check("$batch: a request depending on a failed request -> 424 Failed Dependency", by_id.get("3", {}).get("status") == 424, by_id.get("3"))
    ctx.check("$batch: per-request headers apply (ConsistencyLevel for /users/$count)", str(by_id.get("4", {}).get("body")).strip() == str(len(everyone)),
              by_id.get("4"))
    created = (by_id.get("5") or {}).get("body") or {}
    ctx.check("$batch: request body passed through (created message has the batch subject) and Location header",
              created.get("subject") == f"odata batch {ctx.marker}" and (by_id.get("5") or {}).get("headers", {}).get("Location"), by_id.get("5"))
    ctx.expect(g.get(f"/me/mailFolders/{fid}?$select=displayName"), 200, "$batch: the dependent PATCH ran after the POST and persisted",
               lambda r: by_id.get("6", {}).get("status") == 200 and r.get("displayName") == f"odata-{ctx.marker}-renamed")
    fwd = g.post("/$batch", {"requests": [{"id": "b", "method": "GET", "url": "/me", "dependsOn": ["a"]},
                                          {"id": "a", "method": "GET", "url": f"/users/{uuid.uuid4()}"}]})
    fwd_by = {x.get("id"): x.get("status") for x in fwd.get("responses") or []}
    ctx.check("$batch: dependsOn defines execution order even when the dependency is listed later (b waits for a, a fails -> b 424)",
              fwd.status == 200 and fwd_by == {"a": 404, "b": 424}, fwd_by)
    ctx.expect(g.post("/$batch", {"requests": [{"id": "1", "method": "GET", "url": "/me"}, {"id": "1", "method": "GET", "url": "/me"}]}), 400,
               "$batch: duplicate request ids -> 400 (documented)")
    ctx.expect(g.post("/$batch", {"requests": [{"id": str(i), "method": "GET", "url": "/me"} for i in range(21)]}), 400,
               "$batch with 21 requests -> 400 (limit 20)")
    nobody_ct = g.post("/$batch", {"requests": [{"id": "1", "method": "POST", "url": f"/me/mailFolders/{fid}/messages", "body": {"subject": "no content type"}}]})
    ctx.check("$batch: a body without a Content-Type header is rejected (400, batch or item level)",
              nobody_ct.status == 400 or ((nobody_ct.get("responses") or [{}])[0].get("status") == 400), nobody_ct)
    ctx.expect(g.post(f"{GRAPH_BETA}/$batch", {"requests": [{"id": "1", "method": "GET", "url": "/me?$select=id"}]}), 200,
               "$batch on the beta root resolves relative urls against /beta",
               lambda r: str(((r.get("responses") or [{}])[0].get("body") or {}).get("@odata.context", "")).startswith(GRAPH_BETA))

    # Inner requests carry the caller's token: a User.Read-only client gets 403 inside a 200 batch.
    app = g.post("/applications", {"displayName": f"odata narrow {ctx.marker}", "isFallbackPublicClient": True,
                                   "publicClient": {"redirectUris": ["http://localhost"]}})
    try:
        narrow = ctx.user("lynne", ["User.Read"], client=app.get("appId")) if app.status == 201 else None
    except RuntimeError as error:
        ctx.check("ROPC for the fresh narrow client (fixture)", False, error)
        narrow = None
    if narrow:
        nb = narrow.post("/$batch", {"requests": [{"id": "me", "method": "GET", "url": "/me?$select=id"},
                                                  {"id": "mail", "method": "GET", "url": "/me/messages?$top=1"}]})
        st = {x.get("id"): x.get("status") for x in nb.get("responses") or []}
        ctx.check("$batch inner requests are authorized with the outer token (User.Read: /me 200, /me/messages 403)",
                  nb.status == 200 and st == {"me": 200, "mail": 403}, st)
    else:
        ctx.check("fresh public client for the narrow-token batch (fixture)", False, app)

    # ------------------------------------------------------------------ delta queries
    delta_url = f"/me/mailFolders/{fid}/messages/delta?$select=subject"
    p1 = g.get(delta_url, headers={"Prefer": "odata.maxpagesize=2"})
    ctx.expect(p1, 200, "delta initial round honours Prefer odata.maxpagesize (2 items + @odata.nextLink, Preference-Applied)",
               lambda r: len(r.value) == 2 and r.get("@odata.nextLink") and not r.get("@odata.deltaLink")
               and "odata.maxpagesize=2" in r.headers.get("preference-applied", ""))
    seen, page, link = list(p1.value), p1, p1.get("@odata.nextLink")
    for _ in range(10):
        if not link:
            break
        page = g.get(link, headers={"Prefer": "odata.maxpagesize=2"})
        seen.extend(page.value)
        link = page.get("@odata.nextLink")
    delta_link = page.get("@odata.deltaLink")
    current = ids(g.get(f"/me/mailFolders/{fid}/messages?$select=id").value)
    ctx.check("delta initial round: every message exactly once, then @odata.deltaLink; $select honoured",
              delta_link and sorted(ids(seen)) == sorted(current) and len(seen) == len(set(ids(seen)))
              and all(set(m) <= {"id", "subject"} for m in seen), {"seen": ids(seen), "current": current})
    quiet = g.get(delta_link or "/me")
    ctx.expect(quiet, 200, "deltaLink with no changes -> empty value and a new deltaLink", lambda r: r.value == [] and r.get("@odata.deltaLink"))
    g.patch(f"/me/messages/{msgs[1]}", {"subject": f"odata bravo edited {ctx.marker}"})
    changed = g.get(quiet.get("@odata.deltaLink") or "/me")
    ctx.expect(changed, 200, "after an update the next round returns only the changed message (with the new value)",
               lambda r: [(m.get("id"), m.get("subject")) for m in r.value] == [(msgs[1], f"odata bravo edited {ctx.marker}")])
    g.delete(f"/me/messages/{msgs[2]}")
    removed = g.get(changed.get("@odata.deltaLink") or "/me")
    ctx.expect(removed, 200, "after a delete the next round reports {id, @removed: {reason: deleted}}",
               lambda r: any(m.get("id") == msgs[2] and (m.get("@removed") or {}).get("reason") == "deleted" for m in r.value))
    ctx.expect(g.get(f"/me/mailFolders/{fid}/messages/delta?$deltatoken=not-a-token"), (400, 410), "invalid $deltatoken -> 400/410",
               lambda r: r.error.get("code"))
    ctx.expect(g.get("/users/delta?$select=displayName"), 200, "users/delta initial round ends with @odata.deltaLink (generic delta semantics)",
               lambda r: r.get("@odata.deltaLink") or r.get("@odata.nextLink"))

    # ------------------------------------------------------------------ directoryObject collections are typed
    by_ids = g.post("/directoryObjects/getByIds", {"ids": [USERS["adele"][0], ENGINEERS_GROUP], "types": ["user", "group"]})
    types = {x.get("id"): x.get("@odata.type") for x in by_ids.value}
    ctx.expect(by_ids, 200, "directoryObjects/getByIds: each item carries its derived @odata.type (documented example)",
               lambda r: types == {USERS["adele"][0]: "#microsoft.graph.user", ENGINEERS_GROUP: "#microsoft.graph.group"})

    # ------------------------------------------------------------------ ETag / If-Match (Planner)
    plans = g.get("/planner/plans?$select=id,title").value
    task = g.post("/planner/tasks", {"planId": plans[0].get("id") if plans else "", "title": f"odata etag {ctx.marker}"})
    etag = task.get("@odata.etag")
    ctx.expect(task, 201, "created planner task carries @odata.etag", lambda r: str(etag).startswith("W/\""))
    tid = task.get("id")
    ctx.expect(g.patch(f"/planner/tasks/{tid}", {"title": "stale"}, headers={"If-Match": 'W/"stale-etag"'}), 412,
               "PATCH with a stale If-Match -> 412 Precondition Failed")
    upd = g.patch(f"/planner/tasks/{tid}", {"title": f"odata etag updated {ctx.marker}"}, headers={"If-Match": etag or ""})
    ctx.expect(upd, (200, 204), "PATCH with the current ETag succeeds")
    ctx.check("planner PATCH without Prefer: return=representation -> 204 No Content (documented)", upd.status == 204, repr(upd))
    fresh = g.get(f"/planner/tasks/{tid}")
    ctx.expect(fresh, 200, "the update changed the ETag and persisted the title",
               lambda r: r.get("@odata.etag") and r.get("@odata.etag") != etag and r.get("title") == f"odata etag updated {ctx.marker}")
    ctx.expect(g.patch(f"/planner/tasks/{tid}", {"title": "again"}, headers={"If-Match": etag or ""}), 412, "re-using the old ETag -> 412")
    ctx.expect(g.delete(f"/planner/tasks/{tid}", headers={"If-Match": fresh.get("@odata.etag") or ""}), 204, "DELETE with the current ETag -> 204")

    # ------------------------------------------------------------------ cleanup (best effort)
    g.delete(f"/me/mailFolders/{fid}")
    if app.status == 201:
        g.delete(f"/applications/{app.get('id')}")
    ctx.note(json.dumps({"users": len(everyone), "folder": fid}))
