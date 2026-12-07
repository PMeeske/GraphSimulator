"""Microsoft Search (POST /search/query) and Copilot (Graph) connectors end to end: entity types (driveItem, listItem,
site, message, event, person, externalItem), ranking + paging (from/size, moreResultsAvailable), KQL property
restrictions, security trimming per caller (OneDrive sharing, connector ACLs), request validation and permission
errors, and the connector lifecycle (connection, schema registration operation, items PUT/DELETE) feeding search."""
from harness import HR_SITE, USERS

NAME = "search"
TITLE = "Microsoft Search: entity types, paging, KQL, trimming & permissions; connectors: connection/schema/items -> search"


def fresh_client(ctx, label):
    """A newly registered public client: nothing is consented yet, so its tokens carry exactly the requested scopes
    (Entra adds previously consented scopes to later tokens of the same user + client)."""
    admin = ctx.user("megan", ["Application.ReadWrite.All"])
    created = admin.post("/applications", {"displayName": f"e2e {NAME} {label} {ctx.marker}", "isFallbackPublicClient": True,
                                           "publicClient": {"redirectUris": ["http://localhost"]}})
    if created.status != 201:
        raise RuntimeError(f"cannot register a test client: {created!r}")
    return created.get("appId")


def query(api, entity_types, text, **extra):
    request = {"entityTypes": entity_types, "query": {"queryString": text}}
    request.update(extra)
    return api.post("/search/query", {"requests": [request]})


def container(response):
    value = response.value
    return (value[0].get("hitsContainers") or [{}])[0] if value else {}


def hits(response):
    return container(response).get("hits", [])


def resource_names(response):
    return [h.get("resource", {}).get("name") for h in hits(response)]


def run(ctx):
    m = ctx.marker
    lynne_id = USERS["lynne"][0]
    megan = ctx.user("megan", ["Files.Read.All", "Sites.Read.All", "Mail.Read", "Calendars.Read", "People.Read", "ExternalItem.Read.All"])

    # ------------------------------------------------------------------ files: shape, ranking, paging
    budget = query(megan, ["driveItem"], "budget")
    first = hits(budget)[0] if hits(budget) else {}
    ctx.expect(budget, 200, "driveItem 'budget': Q4 Budget.docx ranks first with hitId, rank 1 and a summary",
               lambda r: first.get("resource", {}).get("name") == "Q4 Budget.docx" and first.get("rank") == 1
               and first.get("hitId") == first.get("resource", {}).get("id") and first.get("summary"))
    ctx.check("hit resources are typed (#microsoft.graph.driveItem) and carry webUrl/parentReference",
              first.get("resource", {}).get("@odata.type") == "#microsoft.graph.driveItem"
              and first.get("resource", {}).get("webUrl", "").startswith("https://") and first.get("resource", {}).get("parentReference"), first)
    ctx.check("response carries searchTerms and a hitsContainer total", budget.value and budget.value[0].get("searchTerms") == ["budget"]
              and container(budget).get("total", 0) >= 1, budget)
    total = container(budget).get("total", 0)
    page1 = query(megan, ["driveItem"], "budget", **{"from": 0, "size": 1})
    page2 = query(megan, ["driveItem"], "budget", **{"from": 1, "size": 1})
    ctx.expect(page1, 200, "paging size=1: one hit and moreResultsAvailable true", lambda r: len(hits(r)) == 1 and container(r).get("moreResultsAvailable") is True)
    ctx.expect(page2, 200, "paging from=1: the next hit with rank 2", lambda r: len(hits(r)) == 1 and hits(r)[0].get("rank") == 2
               and hits(r)[0].get("hitId") != hits(page1)[0].get("hitId"))
    ctx.expect(query(megan, ["driveItem"], "budget", **{"from": total - 1, "size": 5}), 200, "last page: moreResultsAvailable false",
               lambda r: container(r).get("moreResultsAvailable") is False and len(hits(r)) == 1)
    ctx.expect(query(megan, ["driveItem"], "budget", size=5000), 400, "size above 1000 -> 400 BadRequest")

    # ------------------------------------------------------------------ KQL property restrictions
    docx = query(megan, ["driveItem"], "filetype:docx")
    ctx.expect(docx, 200, "KQL filetype:docx returns only .docx files (OneDrive + SharePoint)",
               lambda r: resource_names(r) and all(n.endswith(".docx") for n in resource_names(r))
               and {"Q4 Budget.docx", "Employee Handbook.docx"} <= set(resource_names(r)))
    ctx.expect(query(megan, ["driveItem"], 'filename:"Q4 Budget.docx"'), 200, "KQL filename:\"...\" restricts to that file",
               lambda r: resource_names(r) == ["Q4 Budget.docx"])

    # ------------------------------------------------------------------ SharePoint entity types
    ctx.expect(query(megan, ["listItem"], "travel"), 200, "listItem 'travel' finds the Policies item (DispForm webUrl)",
               lambda r: any(h.get("resource", {}).get("webUrl", "").endswith("/Lists/Policies/DispForm.aspx?ID=2") for h in hits(r)))
    ctx.expect(query(megan, ["site"], "human resources"), 200, "site 'human resources' finds the HR site",
               lambda r: HR_SITE in [h.get("resource", {}).get("id") for h in hits(r)]
               and all(h.get("resource", {}).get("@odata.type") == "#microsoft.graph.site" for h in hits(r)))
    ctx.expect(query(megan, ["driveItem", "listItem", "site"], "travel"), 200, "content types (driveItem+listItem+site) combine in one request",
               lambda r: {h.get("resource", {}).get("@odata.type") for h in hits(r)} >= {"#microsoft.graph.driveItem", "#microsoft.graph.listItem"})

    # ------------------------------------------------------------------ mail, calendar, people
    mail = query(megan, ["message"], "Mark 9 roadmap")
    # Other features add mail/events to the same mailbox (e.g. replies), so assert membership, not the exact top hit.
    ctx.expect(mail, 200, "message search over Megan's mailbox finds the seeded roadmap mail; every hit is a message",
               lambda r: "Mark 9 roadmap review" in [h.get("resource", {}).get("subject") for h in hits(r)]
               and all(h.get("resource", {}).get("@odata.type") == "#microsoft.graph.message" for h in hits(r)))
    ctx.expect(query(megan, ["event"], "Q4 Budget Review"), 200, "event search over Megan's calendar",
               lambda r: "Q4 Budget Review" in [h.get("resource", {}).get("subject") for h in hits(r)]
               and all(h.get("resource", {}).get("@odata.type") == "#microsoft.graph.event" for h in hits(r)))
    ctx.expect(query(megan, ["person"], "Adele"), 200, "person search finds Adele Vance",
               lambda r: any(h.get("resource", {}).get("displayName") == "Adele Vance" for h in hits(r)))
    ctx.expect(query(megan, ["message", "driveItem"], "budget"), 400, "message + driveItem in one request -> 400 (unsupported combination)",
               lambda r: "combination" in r.error.get("message", ""))
    ctx.expect(query(megan, ["message"], "budget", size=50), 200, "message results are capped at 25 per page",
               lambda r: len(hits(r)) <= 25)

    # ------------------------------------------------------------------ request validation
    ctx.expect(megan.post("/search/query", {"requests": []}), 400, "empty requests -> 400 BadRequest")
    ctx.expect(query(megan, ["driveItem"], "  "), 400, "blank queryString -> 400")
    ctx.expect(query(megan, ["unicorn"], "x"), 400, "unknown entity type -> 400")

    # ------------------------------------------------------------------ permissions and trimming
    lynne = ctx.user("lynne", ["Files.Read.All", "Sites.Read.All", "ExternalItem.Read.All"], client=fresh_client(ctx, "no-mail"))
    ctx.expect(query(lynne, ["message"], "roadmap"), 403, "message search without Mail.Read -> 403 naming the required permissions",
               lambda r: "Mail.Read" in r.error.get("message", ""))
    lynne_files = query(lynne, ["driveItem"], "budget")
    ctx.expect(lynne_files, 200, "security trimming: Lynne's file search does not return Megan's private OneDrive files",
               lambda r: "Q4 Budget.docx" not in resource_names(r))
    ctx.expect(query(lynne, ["driveItem"], "handbook"), 200, "...but does return SharePoint site documents",
               lambda r: "Employee Handbook.docx" in resource_names(r))
    app = ctx.app()
    ctx.expect(query(app, ["driveItem"], "budget"), 400, "application permission without region -> 400",
               lambda r: "Region is required" in r.error.get("message", ""))
    ctx.expect(query(app, ["driveItem"], "budget", region="EUR"), 200, "application permission + region searches all tenant files",
               lambda r: "Q4 Budget.docx" in resource_names(r))
    ctx.expect(query(app, ["message"], "roadmap", region="EUR"), 403, "message search is not supported with application permissions")

    # ------------------------------------------------------------------ connectors: seeded connection + ACL trimming
    kb = {"contentSources": ["/external/connections/contosokb"]}
    megan_kb = query(megan, ["externalItem"], "Mark 9", **kb)
    ids = [h.get("hitId") for h in hits(megan_kb)]
    ctx.expect(megan_kb, 200, "externalItem search (contosokb) returns typed connector hits with contentSource",
               lambda r: "kb-1001" in ids and hits(r)[0].get("contentSource") == "/external/connections/contosokb"
               and hits(r)[0].get("resource", {}).get("@odata.type") == "#microsoft.graph.externalConnectors.externalItem")
    ctx.check("connector ACL: kb-1002 (granted to Lynne only) is trimmed for Megan", "kb-1002" not in ids, ids)
    lynne_kb = query(lynne, ["externalItem"], "Mark 9", **kb)
    ctx.expect(lynne_kb, 200, "...and visible to Lynne", lambda r: {"kb-1001", "kb-1002"} <= {h.get("hitId") for h in hits(r)})

    # ------------------------------------------------------------------ connectors: full lifecycle
    admin = ctx.user("megan", ["ExternalConnection.ReadWrite.OwnedBy", "ExternalItem.ReadWrite.OwnedBy", "ExternalItem.Read.All"])
    cid = f"tickets{m}"
    conn = admin.post("/external/connections", {"id": cid, "name": f"Tickets {m}", "description": "Helpdesk tickets"})
    ctx.expect(conn, 201, "POST /external/connections -> 201 with state draft and a Location",
               lambda r: r.get("state") == "draft" and r.headers.get("location", "").endswith(f"/external/connections/{cid}"))
    ctx.expect(admin.post("/external/connections", {"id": "x!", "name": "bad"}), 400, "an invalid connection id -> 400")
    ctx.expect(admin.post("/external/connections", {"id": cid, "name": "dup"}), 409, "a duplicate connection id -> 409")
    ctx.expect(admin.patch(f"/external/connections/{cid}", {"description": f"Helpdesk tickets {m}"}), 204, "PATCH connection -> 204 No Content")
    ctx.expect(admin.get(f"/external/connections/{cid}"), 200, "the update is persisted", lambda r: r.get("description") == f"Helpdesk tickets {m}")
    schema = admin.patch(f"/external/connections/{cid}/schema", {"baseType": "microsoft.graph.externalItem", "properties": [
        {"name": "title", "type": "String", "isSearchable": True, "isRetrievable": True, "labels": ["title"]},
        {"name": "priority", "type": "String", "isQueryable": True, "isRetrievable": True}]})
    operation = schema.headers.get("location", "")
    ctx.expect(schema, 202, "PATCH schema -> 202 Accepted with a connectionOperation Location", lambda r: f"/external/connections/{cid}/operations/" in operation)
    ctx.expect(admin.get(operation or f"/external/connections/{cid}/operations/none"), 200, "the operation completes",
               lambda r: r.get("status") == "completed")
    ctx.expect(admin.get(f"/external/connections/{cid}"), 200, "connection state becomes ready", lambda r: r.get("state") == "ready")
    ctx.expect(admin.get(f"/external/connections/{cid}/schema"), 200, "GET schema returns the registered properties",
               lambda r: [p.get("name") for p in r.get("properties", [])] == ["title", "priority"])
    ctx.expect(admin.patch(f"/external/connections/{cid}/schema", {"baseType": "microsoft.graph.externalItem", "properties": []}), 400,
               "a schema without properties -> 400")

    public = admin.put(f"/external/connections/{cid}/items/t-1", {
        "acl": [{"type": "everyone", "value": "everyone", "accessType": "grant"}],
        "properties": {"title": f"Printer jam {m}", "priority": "high"},
        "content": {"type": "text", "value": f"The floor 12 printer jams on duplex jobs {m}."}})
    ctx.expect(public, 200, "PUT items/t-1 (ACL everyone) -> 200")
    restricted = admin.put(f"/external/connections/{cid}/items/t-2", {
        "acl": [{"type": "user", "value": lynne_id, "accessType": "grant"}],
        "properties": {"title": f"Payroll printer {m}", "priority": "low"},
        "content": {"type": "text", "value": f"Confidential payroll printer jams {m}."}})
    ctx.expect(restricted, 200, "PUT items/t-2 (ACL: Lynne only) -> 200")
    ctx.expect(admin.put(f"/external/connections/{cid}/items/t-3", {"properties": {"title": "x"}}), 400, "PUT an item without acl -> 400")
    again = admin.put(f"/external/connections/{cid}/items/t-1", {
        "acl": [{"type": "everyone", "value": "everyone", "accessType": "grant"}],
        "properties": {"title": f"Printer jam {m} (resolved)", "priority": "high"},
        "content": {"type": "text", "value": f"The floor 12 printer jams on duplex jobs {m}. Resolved by replacing the fuser."}})
    ctx.expect(again, 200, "PUT the same item id again replaces it (upsert)")
    ctx.expect(admin.get(f"/external/connections/{cid}/items/t-1"), 200, "GET the item shows the replaced properties",
               lambda r: r.get("properties", {}).get("title") == f"Printer jam {m} (resolved)")

    source = {"contentSources": [f"/external/connections/{cid}"]}
    megan_hits = query(megan, ["externalItem"], f"printer {m}", **source)
    ctx.expect(megan_hits, 200, "search (new connection) as Megan finds the public ticket only",
               lambda r: [h.get("hitId") for h in hits(r)] == ["t-1"])
    ctx.expect(query(lynne, ["externalItem"], f"printer {m}", **source), 200, "Lynne also finds the ticket granted to her",
               lambda r: {"t-1", "t-2"} == {h.get("hitId") for h in hits(r)})
    ctx.expect(query(megan, ["externalItem"], "fuser"), 200, "without contentSources every connection is searched (replaced content indexed)",
               lambda r: "t-1" in [h.get("hitId") for h in hits(r)])
    ctx.expect(admin.delete(f"/external/connections/{cid}/items/t-1"), 204, "DELETE an item -> 204")
    ctx.expect(query(megan, ["externalItem"], f"printer {m}", **source), 200, "the deleted item disappears from search",
               lambda r: hits(r) == [])

    reader = ctx.user("diego", ["ExternalItem.Read.All"], client=fresh_client(ctx, "items-read"))
    ctx.expect(reader.post("/external/connections", {"id": f"nope{m}", "name": "nope"}), 403, "ExternalItem.Read.All cannot create connections")
    ctx.expect(reader.put(f"/external/connections/{cid}/items/t-9", {"acl": [{"type": "everyone", "value": "everyone", "accessType": "grant"}]}),
               403, "...nor write items")
    ctx.expect(admin.delete(f"/external/connections/{cid}"), 204, "DELETE the connection -> 204")
    ctx.expect(admin.get(f"/external/connections/{cid}"), 404, "the connection is gone")
    ctx.expect(query(lynne, ["externalItem"], f"printer {m}"), 200, "its items are no longer searchable",
               lambda r: "t-2" not in [h.get("hitId") for h in hits(r)])
