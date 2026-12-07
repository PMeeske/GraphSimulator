"""SharePoint sites end to end: site addressing (root, hostname, server-relative path, search), lists and columns,
list items with fields (required/unknown-field validation, indexed-column filtering and the Prefer opt-in), the site
document library, modern pages (create, cast, publish), followed sites, least-privilege and app-only permission checks,
and the cross-feature effect on Microsoft Search."""
from harness import HR_SITE, ROOT_SITE

NAME = "sites"
TITLE = "SharePoint: site addressing & search, lists/columns/items+fields, indexed filters, document library, pages, followedSites"

PREFER_NON_INDEXED = {"Prefer": "HonorNonIndexedQueriesWarningMayFailRandomly"}


def fresh_client(ctx, label):
    """A newly registered public client: nothing is consented yet, so its tokens carry exactly the requested scopes
    (Entra adds previously consented scopes to later tokens of the same user + client)."""
    admin = ctx.user("megan", ["Application.ReadWrite.All"])
    created = admin.post("/applications", {"displayName": f"e2e {NAME} {label} {ctx.marker}", "isFallbackPublicClient": True,
                                           "publicClient": {"redirectUris": ["http://localhost"]}})
    if created.status != 201:
        raise RuntimeError(f"cannot register a test client: {created!r}")
    return created.get("appId")


def titles(response):
    return [x.get("fields", {}).get("Title") for x in response.value]


def run(ctx):
    m = ctx.marker
    megan = ctx.user("megan", ["Sites.ReadWrite.All", "Files.ReadWrite.All"])

    # ------------------------------------------------------------------ site addressing
    root = megan.get("/sites/root")
    ctx.expect(root, 200, "GET /sites/root: tenant root site with siteCollection.hostname and composite id",
               lambda r: r.get("siteCollection", {}).get("hostname") == "contoso.sharepoint.com"
               and r.get("webUrl") == "https://contoso.sharepoint.com" and r.get("id", "").count(",") == 2)
    ctx.check("seeded root site id matches the harness constant", root.get("id") == ROOT_SITE, root.get("id"))
    ctx.expect(megan.get("/sites/contoso.sharepoint.com"), 200, "GET /sites/{hostname} addresses the same root site",
               lambda r: r.get("id") == root.get("id"))
    hr = megan.get("/sites/contoso.sharepoint.com:/sites/hr")
    ctx.expect(hr, 200, "GET /sites/{hostname}:/sites/hr (server-relative path) resolves the HR site",
               lambda r: r.get("id") == HR_SITE and r.get("name") == "hr" and r.get("webUrl") == "https://contoso.sharepoint.com/sites/hr")
    ctx.expect(megan.get("/sites/contoso.sharepoint.com:/sites/does-not-exist"), 404, "unknown server-relative path -> 404 itemNotFound",
               lambda r: r.error.get("code") == "itemNotFound")
    ctx.expect(megan.get(f"/sites/{HR_SITE}"), 200, "GET /sites/{composite id}", lambda r: r.get("displayName") == "Human Resources")
    ctx.expect(megan.get("/sites?search=human"), 200, "/sites?search=human finds the HR site (and not the root site)",
               lambda r: HR_SITE in [x.get("id") for x in r.value] and root.get("id") not in [x.get("id") for x in r.value])
    path_lists = megan.get("/sites/contoso.sharepoint.com:/sites/hr:/lists")
    ctx.expect(path_lists, 200, "path navigation /sites/{host}:/sites/hr:/lists lists the HR site's lists",
               lambda r: {"Documents", "Policies"} <= {x.get("displayName") for x in r.value})

    # ------------------------------------------------------------------ lists
    lists = megan.get(f"/sites/{HR_SITE}/lists")
    by_name = {x.get("displayName"): x for x in lists.value}
    ctx.expect(lists, 200, "site lists: the default 'Documents' library (documentLibrary) and the Policies list (genericList)",
               lambda r: by_name.get("Documents", {}).get("list", {}).get("template") == "documentLibrary"
               and by_name.get("Policies", {}).get("list", {}).get("template") == "genericList")
    policies = by_name.get("Policies", {}).get("id", "none")
    seeded = megan.get(f"/sites/{HR_SITE}/lists/{policies}/items?$expand=fields")
    ctx.expect(seeded, 200, "Policies items with $expand=fields return the seeded fieldValueSets",
               lambda r: {"Vacation policy", "Travel booking"} <= set(titles(r)))

    list_name = f"Expenses {m}"
    created = megan.post(f"/sites/{HR_SITE}/lists", {
        "displayName": list_name,
        "columns": [{"name": "Status", "text": {}, "indexed": True},
                    {"name": "Amount", "number": {}, "required": True},
                    {"name": "Notes", "text": {"allowMultipleLines": True}}],
        "list": {"template": "genericList"}})
    ctx.expect(created, 201, "create a genericList with columns -> 201 with webUrl under /Lists/",
               lambda r: r.get("displayName") == list_name and r.get("list", {}).get("template") == "genericList"
               and "/sites/hr/Lists/" in r.get("webUrl", ""))
    lid = created.get("id", "none")
    columns = megan.get(f"/sites/{HR_SITE}/lists/{lid}/columns")
    ctx.expect(columns, 200, "the list's columns include Title plus the three supplied columns",
               lambda r: {"Title", "Status", "Amount", "Notes"} <= {c.get("name") for c in r.value})
    ctx.expect(megan.post(f"/sites/{HR_SITE}/lists/{lid}/columns", {"name": "CostCenter", "text": {}}), 201,
               "add a column (POST /lists/{id}/columns) -> 201", lambda r: r.get("name") == "CostCenter")

    # ------------------------------------------------------------------ list items + fields
    item = megan.post(f"/sites/{HR_SITE}/lists/{lid}/items", {"fields": {"Title": f"Flight {m}", "Status": "Submitted", "Amount": 420}})
    ctx.expect(item, 201, "create a list item with fields -> 201: integer id, DispForm webUrl, createdBy Megan",
               lambda r: r.get("id") == "1" and r.get("webUrl", "").endswith("DispForm.aspx?ID=1")
               and r.get("createdBy", {}).get("user", {}).get("displayName") == "Megan Bowen"
               and r.get("fields", {}).get("Amount") == 420)
    second = megan.post(f"/sites/{HR_SITE}/lists/{lid}/items", {"fields": {"Title": f"Hotel {m}", "Status": "Approved", "Amount": 310}})
    ctx.expect(second, 201, "second item gets the next integer id", lambda r: r.get("id") == "2")
    ctx.expect(megan.post(f"/sites/{HR_SITE}/lists/{lid}/items", {"fields": {"Title": "No amount"}}), 400,
               "an item without a required column -> 400 invalidRequest", lambda r: "Amount" in r.error.get("message", ""))
    ctx.expect(megan.post(f"/sites/{HR_SITE}/lists/{lid}/items", {"fields": {"Title": "x", "Amount": 1, "Bogus": 1}}), 400,
               "an unknown field -> 400 invalidRequest", lambda r: "Bogus" in r.error.get("message", ""))
    iid = item.get("id", "0")
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{lid}/items/{iid}?$expand=fields"), 200, "GET item ?$expand=fields",
               lambda r: r.get("fields", {}).get("Status") == "Submitted")
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{lid}/items/{iid}/fields"), 200, "GET items/{id}/fields returns the fieldValueSet",
               lambda r: r.get("Title") == f"Flight {m}" and r.get("Amount") == 420)
    upd = megan.patch(f"/sites/{HR_SITE}/lists/{lid}/items/{iid}/fields", {"Status": "Approved", "Notes": "Approved by finance"})
    ctx.expect(upd, 200, "PATCH items/{id}/fields updates only the given fields and returns the full set",
               lambda r: r.get("Status") == "Approved" and r.get("Notes") == "Approved by finance" and r.get("Amount") == 420)
    ctx.expect(megan.patch(f"/sites/{HR_SITE}/lists/{lid}/items/{iid}/fields", {"Amount": ""}), 400,
               "clearing a required field -> 400")
    ctx.expect(megan.patch(f"/sites/{HR_SITE}/lists/{lid}/items/{iid}/fields", {"Nope": "x"}), 400,
               "PATCH with an unknown field -> 400")
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{lid}/items/{iid}"), 200, "the item records lastModifiedBy Megan",
               lambda r: r.get("lastModifiedBy", {}).get("user", {}).get("displayName") == "Megan Bowen")

    # Filtering on fields: indexed columns are fine, non-indexed ones need the Prefer opt-in (SharePoint behaviour).
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{lid}/items?$expand=fields&$filter=fields/Status eq 'Approved'"), 200,
               "$filter on an indexed column (Status) works without opting in", lambda r: sorted(titles(r)) == sorted([f"Flight {m}", f"Hotel {m}"]))
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{lid}/items?$expand=fields&$filter=fields/Amount gt 400"), 400,
               "$filter on a non-indexed column without Prefer -> 400 naming the field",
               lambda r: "Amount" in r.error.get("message", "") and "HonorNonIndexedQueriesWarningMayFailRandomly" in r.error.get("message", ""))
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{lid}/items?$expand=fields&$filter=fields/Amount gt 400", headers=PREFER_NON_INDEXED), 200,
               "...and with Prefer: HonorNonIndexedQueriesWarningMayFailRandomly it filters", lambda r: titles(r) == [f"Flight {m}"])
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{policies}/items?$expand=fields&$filter=fields/Category eq 'Travel'", headers=PREFER_NON_INDEXED),
               200, "seeded Policies list filtered by Category", lambda r: titles(r) == ["Travel booking"])

    ctx.expect(megan.delete(f"/sites/{HR_SITE}/lists/{lid}/items/{second.get('id')}"), 204, "DELETE a list item -> 204")
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{lid}/items/{second.get('id')}"), 404, "the deleted item is gone")
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{lid}/items?$expand=fields"), 200, "one item left", lambda r: titles(r) == [f"Flight {m}"])

    # ------------------------------------------------------------------ the site's document library
    drive = megan.get(f"/sites/{HR_SITE}/drive")
    ctx.expect(drive, 200, "GET /sites/{id}/drive: the Documents library (driveType documentLibrary)",
               lambda r: r.get("driveType") == "documentLibrary" and r.get("name") == "Documents")
    ctx.expect(megan.get(f"/sites/{HR_SITE}/drives"), 200, "GET /sites/{id}/drives lists it", lambda r: drive.get("id") in [d.get("id") for d in r.value])
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{by_name.get('Documents', {}).get('id', 'none')}/drive"), 200,
               "GET /lists/{documents-library}/drive is the same drive", lambda r: r.get("id") == drive.get("id"))
    ctx.expect(megan.get(f"/sites/{HR_SITE}/lists/{policies}/drive"), 404, "a generic list has no drive (404 itemNotFound)",
               lambda r: r.error.get("code") == "itemNotFound")
    docs = megan.get(f"/sites/{HR_SITE}/drive/root/children")
    ctx.expect(docs, 200, "the library contains the seeded HR documents",
               lambda r: {"Employee Handbook.docx", "Travel Policy.docx"} <= {x.get("name") for x in r.value})
    # Graph does not resolve a site path and an item path in one URL ("Resource not found for the segment 'root:'"):
    # clients resolve the site first, then address the item by path under its drive.
    ctx.expect(megan.get("/sites/contoso.sharepoint.com:/sites/hr:/drive/root:/Travel Policy.docx"), (400, 404),
               "site path + item path in one URL is rejected like Graph", lambda r: "segment 'root:'" in r.error.get("message", ""))
    ctx.expect(megan.get(f"/sites/{hr.get('id')}/drive/root:/Travel Policy.docx"), 200,
               "two-step: resolved site id + drive path addressing", lambda r: r.get("name") == "Travel Policy.docx")
    ctx.expect(megan.get("/sites/contoso.sharepoint.com:/sites/hr:/drives"), 200, "site path + :/drives navigation works",
               lambda r: drive.get("id") in [d.get("id") for d in r.value])
    upload = megan.put(f"/sites/{HR_SITE}/drive/root:/Onboarding {m}.txt:/content",
                       raw=f"Onboarding checklist {m}: laptop, badge, benefits enrolment".encode(), content_type="text/plain")
    ctx.expect(upload, 201, "upload a file into the site library",
               lambda r: r.get("webUrl", "").startswith("https://contoso.sharepoint.com/sites/hr/Shared%20Documents/")
               and r.get("parentReference", {}).get("driveId") == drive.get("id"))

    # ------------------------------------------------------------------ pages
    page = megan.post(f"/sites/{HR_SITE}/pages", {"@odata.type": "#microsoft.graph.sitePage", "name": f"benefits-{m}.aspx",
                                                  "title": f"Benefits update {m}", "pageLayout": "article"})
    ctx.expect(page, 201, "create a site page -> 201 draft under /SitePages/",
               lambda r: r.get("publishingState", {}).get("level") == "draft" and r.get("webUrl", "").endswith(f"/SitePages/benefits-{m}.aspx"))
    pid = page.get("id", "none")
    ctx.expect(megan.get(f"/sites/{HR_SITE}/pages/microsoft.graph.sitePage"), 200, "list pages via the sitePage cast",
               lambda r: pid in [p.get("id") for p in r.value])
    ctx.expect(megan.get(f"/sites/{HR_SITE}/pages/{pid}/microsoft.graph.sitePage"), 200, "get the page via the sitePage cast",
               lambda r: r.get("title") == f"Benefits update {m}")
    ctx.expect(megan.post(f"/sites/{HR_SITE}/pages/{pid}/microsoft.graph.sitePage/publish", {}), 204, "publish -> 204 No Content")
    ctx.expect(megan.get(f"/sites/{HR_SITE}/pages/{pid}"), 200, "the page is now published",
               lambda r: r.get("publishingState", {}).get("level") == "published")

    # ------------------------------------------------------------------ followed sites
    follow = megan.post("/me/followedSites/add", {"value": [{"id": HR_SITE}]})
    ctx.expect(follow, 200, "POST /me/followedSites/add -> 200 with the followed site", lambda r: [s.get("id") for s in r.value] == [HR_SITE])
    ctx.expect(megan.get("/me/followedSites"), 200, "GET /me/followedSites lists HR", lambda r: HR_SITE in [s.get("id") for s in r.value])
    ctx.expect(megan.post("/me/followedSites/add", {"value": [{"id": "contoso.sharepoint.com,00000000-0000-0000-0000-000000000000,00000000-0000-0000-0000-000000000000"}]}),
               404, "following an unknown site -> 404")
    ctx.expect(megan.post("/me/followedSites/remove", {"value": [{"id": HR_SITE}]}), 204, "POST /me/followedSites/remove -> 204")
    ctx.expect(megan.get("/me/followedSites"), 200, "HR is no longer followed", lambda r: HR_SITE not in [s.get("id") for s in r.value])

    # ------------------------------------------------------------------ least privilege and app-only
    reader = ctx.user("adele", ["Sites.Read.All"], client=fresh_client(ctx, "sites-read"))
    ctx.expect(reader.get(f"/sites/{HR_SITE}/lists/{lid}/items?$expand=fields"), 200, "Sites.Read.All reads list items",
               lambda r: titles(r) == [f"Flight {m}"])
    ctx.expect(reader.post(f"/sites/{HR_SITE}/lists/{lid}/items", {"fields": {"Title": "x", "Amount": 1}}), 403,
               "Sites.Read.All cannot create list items (403 accessDenied)", lambda r: r.error.get("code") == "accessDenied")
    ctx.expect(reader.post(f"/sites/{HR_SITE}/lists", {"displayName": f"Nope {m}"}), 403, "Sites.Read.All cannot create lists")
    ctx.expect(reader.patch(f"/sites/{HR_SITE}/lists/{lid}/items/{iid}/fields", {"Status": "Rejected"}), 403,
               "Sites.Read.All cannot update fields")
    app = ctx.app()  # Sites.Read.All application permission
    ctx.expect(app.get(f"/sites/{HR_SITE}/lists/{lid}/items/{iid}/fields"), 200, "app-only Sites.Read.All reads fields",
               lambda r: r.get("Status") == "Approved")
    ctx.expect(app.post(f"/sites/{HR_SITE}/lists/{lid}/items", {"fields": {"Title": "x", "Amount": 1}}), 403,
               "app-only Sites.Read.All cannot write")
    nobody = ctx.user("lynne", ["User.Read"], client=fresh_client(ctx, "user-read"))
    ctx.expect(nobody.get(f"/sites/{HR_SITE}"), 403, "a token without any Sites scope -> 403 accessDenied",
               lambda r: r.error.get("code") == "accessDenied")

    # ------------------------------------------------------------------ cross-feature: Microsoft Search sees the new data
    searcher = ctx.user("megan", ["Files.Read.All", "Sites.Read.All"])
    found = searcher.post("/search/query", {"requests": [{"entityTypes": ["listItem"], "query": {"queryString": f"Flight {m}"}}]})
    urls = [h.get("resource", {}).get("webUrl") for c in (found.value[0].get("hitsContainers") if found.value else []) for h in c.get("hits", [])]
    ctx.check("Microsoft Search (listItem) finds the new list item by its title", found.status == 200 and item.get("webUrl") in urls, found)
    files = searcher.post("/search/query", {"requests": [{"entityTypes": ["driveItem"], "query": {"queryString": f"onboarding checklist {m}"}}]})
    names = [h.get("resource", {}).get("name") for c in (files.value[0].get("hitsContainers") if files.value else []) for h in c.get("hits", [])]
    ctx.check("Microsoft Search (driveItem) finds the file uploaded to the site library", files.status == 200 and f"Onboarding {m}.txt" in names, files)
