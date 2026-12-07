"""OneDrive (Microsoft Graph files) end to end: drives and path addressing, uploads (simple + resumable upload
sessions), conflict behaviour, rename/move/copy, the recycle bin and delta, sharing links and invitations (with the
access they grant and revoke), app-only and least-privilege permission checks, and the cross-feature effects on mail
(invitation email) and Microsoft Search."""
import re
import uuid

from harness import GRAPH, USERS, SALES_TEAM

NAME = "files"
TITLE = "OneDrive: drive/path addressing, uploads & upload sessions, conflicts, move/copy, recycle bin + delta, sharing"

ETAG = re.compile(r'^"\{[0-9a-fA-F-]{36}\},(\d+)"$')
CTAG = re.compile(r'^"c:\{[0-9a-fA-F-]{36}\},(\d+)"$')


def fresh_client(ctx, label):
    """A newly registered public client: nothing is consented yet, so its tokens carry exactly the requested scopes
    (Entra adds previously consented scopes to later tokens of the same user + client)."""
    admin = ctx.user("megan", ["Application.ReadWrite.All"])
    created = admin.post("/applications", {"displayName": f"e2e {NAME} {label} {ctx.marker}", "isFallbackPublicClient": True,
                                           "publicClient": {"redirectUris": ["http://localhost"]}})
    if created.status != 201:
        raise RuntimeError(f"cannot register a test client: {created!r}")
    return created.get("appId")


def version(tag, pattern):
    match = pattern.match(tag or "")
    return int(match.group(1)) if match else -1


def names(response):
    return [x.get("name") for x in response.value]


def run(ctx):
    m = ctx.marker
    megan_id, adele_id = USERS["megan"][0], USERS["adele"][0]
    megan = ctx.user("megan", ["Files.ReadWrite.All", "Sites.ReadWrite.All", "Mail.Read"])
    t = ctx.transport

    # ------------------------------------------------------------------ the drive and its root
    drive = megan.get("/me/drive")
    ctx.expect(drive, 200, "GET /me/drive: business OneDrive owned by Megan, with quota",
               lambda r: r.get("driveType") == "business" and r.get("owner", {}).get("user", {}).get("id") == megan_id
               and r.get("quota", {}).get("total", 0) > 0 and r.get("id", "").startswith("b!"))
    root = megan.get("/me/drive/root")
    ctx.expect(root, 200, "GET /me/drive/root: root facet, folder with children, parentReference.driveId = drive id",
               lambda r: r.get("root") == {} and r.get("folder", {}).get("childCount", 0) >= 2
               and r.get("parentReference", {}).get("driveId") == drive.get("id"))
    children = megan.get("/me/drive/root/children")
    ctx.expect(children, 200, "root/children lists the seeded Projects folder and notes.txt with parentReference.path /drive/root:",
               lambda r: {"Projects", "notes.txt"} <= set(names(r))
               and all(x.get("parentReference", {}).get("path") == "/drive/root:" for x in r.value))

    # ------------------------------------------------------------------ path addressing + content
    q4 = megan.get("/me/drive/root:/Projects/Q4 Budget.docx")
    ctx.expect(q4, 200, "path addressing /root:/Projects/Q4 Budget.docx resolves the file (docx MIME type, parent path, author)",
               lambda r: r.get("name") == "Q4 Budget.docx" and r.get("file", {}).get("mimeType", "").endswith("wordprocessingml.document")
               and r.get("parentReference", {}).get("path") == "/drive/root:/Projects"
               and r.get("createdBy", {}).get("user", {}).get("displayName") == "Megan Bowen")
    ctx.check("driveItem carries eTag/cTag in Graph format and a pre-authenticated @microsoft.graph.downloadUrl",
              ETAG.match(q4.get("eTag") or "") and CTAG.match(q4.get("cTag") or "")
              and str(q4.get("@microsoft.graph.downloadUrl", "")).startswith("https://"), q4)
    projects = megan.get("/me/drive/root:/Projects")
    ctx.expect(megan.get("/me/drive/root:/Projects:/children"), 200, "children by path (/root:/Projects:/children)",
               lambda r: {"Q4 Budget.docx", "Marketing Plan 2027.pptx"} <= set(names(r)))
    content = megan.get(f"/me/drive/items/{q4.get('id')}/content")
    ctx.expect(content, 200, "GET /items/{id}/content returns the document bytes with its MIME type",
               lambda r: "Total budget: $250,000" in r.text and "wordprocessingml" in r.headers.get("content-type", ""))
    ctx.expect(megan.get("/me/drive/root:/Projects/Q4 Budget.docx:/content"), 200, "content by path (/root:/path:/content) is the same stream",
               lambda r: r.body == content.body)
    ctx.expect(megan.get("/me/drive/root:/Projects/does-not-exist.docx"), 404, "unknown path -> 404 itemNotFound",
               lambda r: r.error.get("code") == "itemNotFound")

    # ------------------------------------------------------------------ folders + conflictBehavior
    folder_name = f"E2E Files {m}"
    folder = megan.post("/me/drive/root/children", {"name": folder_name, "folder": {}, "@microsoft.graph.conflictBehavior": "fail"})
    ctx.expect(folder, 201, "create folder (conflictBehavior fail) -> 201 with folder.childCount 0 under root",
               lambda r: r.get("folder", {}).get("childCount") == 0 and r.get("parentReference", {}).get("id") == root.get("id"))
    fid = folder.get("id")
    ctx.expect(megan.post("/me/drive/root/children", {"name": folder_name, "folder": {}, "@microsoft.graph.conflictBehavior": "fail"}),
               409, "same name again with conflictBehavior fail -> 409 nameAlreadyExists", lambda r: r.error.get("code") == "nameAlreadyExists")
    renamed = megan.post("/me/drive/root/children", {"name": folder_name, "folder": {}, "@microsoft.graph.conflictBehavior": "rename"})
    ctx.expect(renamed, 201, "conflictBehavior rename -> 201 with a de-duplicated name", lambda r: r.get("name") == f"{folder_name} 1")
    ctx.expect(megan.post("/me/drive/root/children", {"name": "bad:name?", "folder": {}}), 400,
               "folder name with invalid characters -> 400 invalidRequest", lambda r: r.error.get("code") == "invalidRequest")

    # ------------------------------------------------------------------ simple upload, replace, conflicts
    body1 = f"Quarterly report draft {m}".encode()
    up = megan.put(f"/me/drive/items/{fid}:/report.txt:/content", raw=body1, content_type="text/plain")
    ctx.expect(up, 201, "PUT /items/{parent}:/report.txt:/content creates the file (201) with size and MIME type",
               lambda r: r.get("size") == len(body1) and r.get("file", {}).get("mimeType") == "text/plain"
               and r.get("parentReference", {}).get("path") == f"/drive/root:/{folder_name}")
    report_id = up.get("id")
    ctx.expect(megan.get(f"/me/drive/items/{report_id}/content"), 200, "GET content returns exactly the uploaded bytes",
               lambda r: r.body == body1)
    body2 = f"Quarterly report FINAL {m} - approved".encode()
    up2 = megan.put(f"/me/drive/items/{fid}:/report.txt:/content", raw=body2, content_type="text/plain")
    ctx.expect(up2, 200, "PUT to an existing file replaces its content (200, same id, new size)",
               lambda r: r.get("id") == report_id and r.get("size") == len(body2))
    ctx.check("replacing content bumps both eTag and cTag versions",
              version(up2.get("eTag"), ETAG) > version(up.get("eTag"), ETAG) and version(up2.get("cTag"), CTAG) > version(up.get("cTag"), CTAG),
              (up.get("eTag"), up2.get("eTag"), up.get("cTag"), up2.get("cTag")))
    ctx.expect(megan.put(f"/me/drive/items/{fid}:/report.txt:/content?@microsoft.graph.conflictBehavior=fail", raw=b"x", content_type="text/plain"),
               409, "PUT with ?@microsoft.graph.conflictBehavior=fail on an existing name -> 409", lambda r: r.error.get("code") == "nameAlreadyExists")
    ctx.expect(megan.put(f"/me/drive/items/{fid}:/report.txt:/content?@microsoft.graph.conflictBehavior=rename", raw=b"x", content_type="text/plain"),
               201, "PUT with conflictBehavior=rename keeps the extension: 'report 1.txt'", lambda r: r.get("name") == "report 1.txt")
    ctx.expect(megan.get(f"/me/drive/items/{fid}"), 200, "parent folder childCount tracks its children (2)",
               lambda r: r.get("folder", {}).get("childCount") == 2)

    # ------------------------------------------------------------------ rename and move
    before = megan.get(f"/me/drive/items/{report_id}")
    ren = megan.patch(f"/me/drive/items/{report_id}", {"name": f"report-{m}.txt"})
    ctx.expect(ren, 200, "PATCH name renames the file: webUrl follows, eTag changes, cTag (content) does not",
               lambda r: r.get("name") == f"report-{m}.txt" and r.get("webUrl", "").endswith(f"/report-{m}.txt")
               and r.get("eTag") != before.get("eTag") and r.get("cTag") == before.get("cTag"))
    ctx.expect(megan.get(f"/me/drive/root:/{folder_name}/report-{m}.txt"), 200, "the new path resolves", lambda r: r.get("id") == report_id)
    ctx.expect(megan.get(f"/me/drive/root:/{folder_name}/report.txt"), 404, "the old path no longer resolves")
    moved = megan.patch(f"/me/drive/items/{report_id}", {"parentReference": {"id": projects.get("id")}})
    ctx.expect(moved, 200, "PATCH parentReference.id moves the file: full parentReference (driveId, path) is rebuilt",
               lambda r: r.get("parentReference", {}).get("id") == projects.get("id")
               and r.get("parentReference", {}).get("path") == "/drive/root:/Projects"
               and r.get("parentReference", {}).get("driveId") == drive.get("id") and "/Projects/" in r.get("webUrl", ""))
    ctx.check("the move updates childCount on both the old and the new parent",
              megan.get(f"/me/drive/items/{fid}").get("folder", {}).get("childCount") == 1
              and megan.get(f"/me/drive/items/{projects.get('id')}").get("folder", {}).get("childCount")
              == projects.get("folder", {}).get("childCount") + 1)
    clash = megan.put(f"/me/drive/items/{fid}:/report-{m}.txt:/content", raw=b"other", content_type="text/plain")
    ctx.expect(megan.patch(f"/me/drive/items/{clash.get('id')}", {"parentReference": {"id": projects.get("id")}}), 409,
               "moving onto an existing name in the destination -> 409 nameAlreadyExists", lambda r: r.error.get("code") == "nameAlreadyExists")
    ctx.expect(megan.patch(f"/me/drive/items/{fid}", {"parentReference": {"id": fid}}), 400,
               "moving a folder into itself -> 400 invalidRequest")

    # ------------------------------------------------------------------ copy (async: 202 + monitor)
    cp = megan.post(f"/me/drive/items/{fid}/copy", {"parentReference": {"driveId": drive.get("id"), "id": projects.get("id")}, "name": f"Copy {m}"})
    ctx.expect(cp, 202, "POST /copy -> 202 Accepted with a Location monitor URL",
               lambda r: "/monitor/" in r.headers.get("location", ""))
    ctx.expect(megan.get(f"/me/drive/root:/Projects/Copy {m}:/children"), 200, "the copied folder carries its subtree (both files)",
               lambda r: {"report 1.txt", f"report-{m}.txt"} <= set(names(r)))
    # The monitor URL is pre-authenticated (learn.microsoft.com/graph/long-running-actions-overview): polled without a token.
    monitor_url = cp.headers.get("location", "")
    monitor_host, _, monitor_path = monitor_url.removeprefix("https://").partition("/")
    monitors = ctx.anonymous(base=f"https://{monitor_host}")
    copied_id = megan.get(f"/me/drive/root:/Projects/Copy {m}").get("id")
    ctx.expect(monitors.get(f"/{monitor_path}"), 202, "GET {monitor URL} without a token -> 202, status completed, resourceId = the new item",
               lambda r: r.get("status") == "completed" and r.get("percentageComplete") == 100 and r.get("resourceId") == copied_id)
    ctx.expect(megan.get(f"/me/drive/items/{copied_id}"), 200, "the monitor's resourceId addresses the copy", lambda r: r.get("name") == f"Copy {m}")
    ctx.expect(monitors.get(f"/{monitor_path.rsplit('/', 1)[0]}/{uuid.uuid4()}"), 404, "an unknown monitor id -> 404 itemNotFound",
               lambda r: r.error.get("code") == "itemNotFound")
    ctx.expect(monitors.call("DELETE", f"/{monitor_path}"), 405, "a monitor cannot be deleted through its URL -> 405")

    # ------------------------------------------------------------------ resumable upload (createUploadSession)
    data = (b"0123456789" * 12) + f"|end of big file {m}".encode()
    session = megan.post(f"/me/drive/root:/{folder_name}/big-{m}.txt:/createUploadSession", {"item": {"@microsoft.graph.conflictBehavior": "rename"}})
    ctx.expect(session, 200, "createUploadSession -> 200 with uploadUrl, expirationDateTime, nextExpectedRanges ['0-']",
               lambda r: r.get("uploadUrl", "").startswith("https://") and r.get("expirationDateTime") and r.get("nextExpectedRanges") == ["0-"])
    url = session.get("uploadUrl", f"{GRAPH}/none")
    # The documented fragment upload: Content-Length + Content-Range, no Authorization and no Content-Type header.
    first = t.request("PUT", url, {"Content-Range": f"bytes 0-59/{len(data)}"}, data[:60])
    ctx.expect(first, 202, "fragment PUT exactly as documented (no Content-Type) -> 202 with nextExpectedRanges",
               lambda r: r.get("nextExpectedRanges") == ["60-"])
    octet = {"Content-Type": "application/octet-stream"}
    if first.status != 202:
        first = t.request("PUT", url, dict(octet, **{"Content-Range": f"bytes 0-59/{len(data)}"}), data[:60])
        ctx.expect(first, 202, "first fragment (with Content-Type) -> 202, nextExpectedRanges ['60-']", lambda r: r.get("nextExpectedRanges") == ["60-"])
    ctx.expect(t.request("GET", url, {}), 200, "GET uploadUrl reports the session status", lambda r: r.get("nextExpectedRanges") == ["60-"])
    ctx.expect(t.request("PUT", url, dict(octet, **{"Content-Range": f"bytes 80-89/{len(data)}"}), data[80:90]), 416,
               "a fragment that skips bytes -> 416 (not the next expected range)")
    last = t.request("PUT", url, dict(octet, **{"Content-Range": f"bytes 60-{len(data) - 1}/{len(data)}"}), data[60:])
    ctx.expect(last, 201, "last fragment commits the file: 201 driveItem with the full size and a MIME type from the extension",
               lambda r: r.get("name") == f"big-{m}.txt" and r.get("size") == len(data) and r.get("file", {}).get("mimeType") == "text/plain")
    ctx.expect(megan.get(f"/me/drive/root:/{folder_name}/big-{m}.txt:/content"), 200, "the committed file has exactly the uploaded bytes",
               lambda r: r.body == data)
    ctx.expect(t.request("GET", url, {}), 404, "the upload session is gone once committed")
    cancel = megan.post(f"/me/drive/root:/{folder_name}/cancel-{m}.txt:/createUploadSession", {})
    ctx.expect(t.request("DELETE", cancel.get("uploadUrl", url), {}), 204, "DELETE uploadUrl cancels a session")
    ctx.expect(megan.get(f"/me/drive/root:/{folder_name}/cancel-{m}.txt"), 404, "a cancelled session never creates the file")

    # ------------------------------------------------------------------ search, recent
    ctx.expect(megan.get("/me/drive/root/search(q='budget')"), 200, "drive search(q='budget') finds the Q4 budget document",
               lambda r: "Q4 Budget.docx" in names(r))
    ctx.expect(megan.get("/me/drive/recent"), 200, "recent lists the files just uploaded", lambda r: f"big-{m}.txt" in names(r))

    # ------------------------------------------------------------------ delta + recycle bin
    items, delta_link = megan.delta("/me/drive/root/delta")
    ctx.check("root/delta enumerates the hierarchy (root, Projects, Q4 Budget.docx, the new folder) and ends with a deltaLink",
              items is not None and delta_link and {"Projects", "Q4 Budget.docx", folder_name} <= {x.get("name") for x in items}
              and any(x.get("root") is not None for x in items), (len(items or []), delta_link))
    fresh_file = megan.put(f"/me/drive/items/{fid}:/after-delta-{m}.txt:/content", raw=b"new after delta", content_type="text/plain")
    victim = megan.get(f"/me/drive/root:/{folder_name}/report 1.txt")
    ctx.expect(megan.delete(f"/me/drive/items/{victim.get('id')}"), 204, "DELETE a file -> 204 (moved to the recycle bin)")
    ctx.expect(megan.get(f"/me/drive/items/{victim.get('id')}"), 404, "a deleted item is gone for GET by id (404 itemNotFound)",
               lambda r: r.error.get("code") == "itemNotFound")
    ctx.expect(megan.get(f"/me/drive/items/{fid}/children"), 200, "children no longer list the deleted file",
               lambda r: "report 1.txt" not in names(r) and f"after-delta-{m}.txt" in names(r))
    changes, next_link = megan.delta(delta_link or "/me/drive/root/delta")
    by_id = {x.get("id"): x for x in changes or []}
    ctx.check("next delta round reports the new file and the deleted one with the `deleted` facet",
              fresh_file.get("id") in by_id and by_id.get(victim.get("id"), {}).get("deleted") is not None
              and next_link and next_link != delta_link, [(x.get("name"), x.get("deleted")) for x in changes or []])
    quiet, _ = megan.delta(next_link or "/me/drive/root/delta")
    ctx.check("a delta round with no changes returns nothing", quiet == [], quiet)
    ctx.expect(megan.delete(f"/me/drive/root:/{folder_name} 1"), 204, "DELETE by path removes the renamed empty folder")
    ctx.expect(megan.post(f"/me/drive/items/{clash.get('id')}/permanentDelete", {}), 204, "permanentDelete -> 204")
    ctx.expect(megan.get(f"/me/drive/items/{clash.get('id')}"), 404, "a permanently deleted item is gone")

    # ------------------------------------------------------------------ sharing links
    link = megan.post(f"/me/drive/items/{q4.get('id')}/createLink", {"type": "view", "scope": "organization"})
    ctx.expect(link, 201, "createLink view/organization -> 201 permission with a sharing link and read role",
               lambda r: r.get("link", {}).get("type") == "view" and r.get("link", {}).get("scope") == "organization"
               and r.get("link", {}).get("webUrl", "").startswith("https://") and r.get("roles") == ["read"])
    ctx.expect(megan.post(f"/me/drive/items/{q4.get('id')}/createLink", {"type": "view", "scope": "organization"}), 200,
               "the same link requested again returns the existing one (200, same id)", lambda r: r.get("id") == link.get("id"))
    ctx.expect(megan.post(f"/me/drive/items/{q4.get('id')}/createLink", {"type": "steal"}), 400, "an unknown link type -> 400")
    ctx.expect(megan.get(f"/me/drive/items/{q4.get('id')}/permissions"), 200, "GET permissions lists the link",
               lambda r: any(p.get("id") == link.get("id") for p in r.value))

    # ------------------------------------------------------------------ invitations: access granted, scoped, revoked
    adele = ctx.user("adele", ["Files.ReadWrite.All", "Mail.Read"])
    shared_folder = megan.post("/me/drive/root/children", {"name": f"Shared {m}", "folder": {}})
    sfid = shared_folder.get("id")
    plan = megan.put(f"/me/drive/items/{sfid}:/launch-plan-{m}.txt:/content", raw=b"Launch plan for the Mark 9 retail event", content_type="text/plain")
    ctx.expect(adele.get(f"/users/{megan_id}/drive/items/{plan.get('id')}"), 403,
               "before sharing, Adele cannot read Megan's file (403 accessDenied)", lambda r: r.error.get("code") == "accessDenied")
    invite = megan.post(f"/me/drive/items/{sfid}/invite", {"recipients": [{"email": "adele@contoso.com"}], "roles": ["read"],
                                                           "requireSignIn": True, "sendInvitation": True, "message": f"Plan {m}"})
    ctx.expect(invite, 200, "invite Adele (read) -> 200 with a user permission",
               lambda r: r.value and r.value[0].get("grantedToV2", {}).get("user", {}).get("id") == adele_id and r.value[0].get("roles") == ["read"])
    ctx.expect(adele.get(f"/users/{megan_id}/drive/items/{plan.get('id')}/content"), 200,
               "after the invite Adele reads a file inside the shared folder", lambda r: b"Mark 9" in r.body)
    ctx.expect(adele.get(f"/users/{megan_id}/drive/items/{q4.get('id')}"), 403, "...but still not Megan's unshared files")
    ctx.expect(adele.put(f"/users/{megan_id}/drive/items/{sfid}:/adele-{m}.txt:/content", raw=b"edit", content_type="text/plain"), 403,
               "a read share does not let Adele upload into the folder (403)")
    ctx.expect(adele.get("/me/drive/sharedWithMe"), 200, "Adele's sharedWithMe lists the folder as a remoteItem",
               lambda r: any(x.get("id") == sfid and x.get("remoteItem", {}).get("parentReference", {}).get("driveId") == drive.get("id")
                             and x.get("folder") is not None for x in r.value))
    inbox = adele.get(f"/me/messages?$filter=contains(subject, 'Shared {m}')&$select=subject,from,body")
    ctx.expect(inbox, 200, "cross-feature: the invitation was delivered to Adele's mailbox from Megan",
               lambda r: any(x.get("from", {}).get("emailAddress", {}).get("address") == "megan@contoso.com" for x in r.value))
    write_invite = megan.post(f"/me/drive/items/{sfid}/invite", {"recipients": [{"email": "adele@contoso.com"}], "roles": ["write"],
                                                                 "requireSignIn": True, "sendInvitation": False})
    adele_up = adele.put(f"/users/{megan_id}/drive/items/{sfid}:/adele-{m}.txt:/content", raw=b"Adele's notes", content_type="text/plain")
    ctx.expect(adele_up, 201, "with a write share Adele uploads into Megan's folder; the file is attributed to Adele",
               lambda r: r.get("createdBy", {}).get("user", {}).get("id") == adele_id)
    perms = megan.get(f"/me/drive/items/{sfid}/permissions")
    for perm in perms.value:
        if perm.get("grantedToV2", {}).get("user", {}).get("id") == adele_id:
            megan.delete(f"/me/drive/items/{sfid}/permissions/{perm.get('id')}")
    ctx.check("both of Adele's grants were listed and removed", len([p for p in perms.value if p.get("grantedToV2")]) == 2
              and write_invite.status == 200, perms)
    ctx.expect(adele.get(f"/users/{megan_id}/drive/items/{plan.get('id')}"), 403, "after the permissions are deleted Adele loses access")

    # ------------------------------------------------------------------ app-only and least privilege
    app = ctx.app()  # Files.Read.All application permission
    ctx.expect(app.get(f"/users/{megan_id}/drive/root:/Projects:/children"), 200,
               "app-only token (Files.Read.All) reads any user's drive", lambda r: "Q4 Budget.docx" in names(r))
    ctx.expect(app.put(f"/users/{megan_id}/drive/root:/app-{m}.txt:/content", raw=b"x", content_type="text/plain"), 403,
               "app-only Files.Read.All cannot write (403 accessDenied)", lambda r: r.error.get("code") == "accessDenied")
    ctx.expect(app.get("/me/drive"), (400, 403), "/me/drive with an app-only token is rejected")
    nobody = ctx.user("diego", ["User.Read"], client=fresh_client(ctx, "user-read"))
    ctx.expect(nobody.get("/me/drive"), 403, "a token without any Files/Sites scope -> 403 accessDenied",
               lambda r: r.error.get("code") == "accessDenied")
    reader = ctx.user("alex", ["Files.Read"], client=fresh_client(ctx, "files-read"))
    ctx.expect(reader.get("/me/drive/root/children"), 200, "delegated Files.Read lists the user's own drive")
    ctx.expect(reader.put(f"/me/drive/root:/alex-{m}.txt:/content", raw=b"x", content_type="text/plain"), 403,
               "delegated Files.Read cannot upload (403)", lambda r: r.error.get("code") == "accessDenied")
    ctx.expect(reader.get(f"/users/{megan_id}/drive/root/children"), 403, "Files.Read does not reach another user's drive")

    # ------------------------------------------------------------------ group (team) drive
    team_file = megan.put(f"/groups/{SALES_TEAM}/drive/root:/Campaign-{m}.txt:/content", raw=b"Team campaign brief", content_type="text/plain")
    ctx.expect(team_file, 201, "upload into the Sales and Marketing team's group drive", lambda r: r.get("parentReference", {}).get("driveType") == "documentLibrary")
    ctx.expect(megan.get(f"/groups/{SALES_TEAM}/drive/root/children"), 200, "the group drive lists the uploaded file",
               lambda r: f"Campaign-{m}.txt" in names(r))

    # ------------------------------------------------------------------ cross-feature: Microsoft Search sees uploads, not deletions
    searcher = ctx.user("megan", ["Files.Read.All", "Sites.Read.All"])
    found = searcher.post("/search/query", {"requests": [{"entityTypes": ["driveItem"], "query": {"queryString": f"approved {m}"}}]})
    hits = [h.get("resource", {}).get("name") for c in (found.value[0].get("hitsContainers") if found.value else []) for h in c.get("hits", [])]
    ctx.check("Microsoft Search (driveItem) finds the freshly uploaded file content", found.status == 200 and f"report-{m}.txt" in hits, found)
    gone = searcher.post("/search/query", {"requests": [{"entityTypes": ["driveItem"], "query": {"queryString": "report 1.txt"}}]})
    gone_hits = [h.get("hitId") for c in (gone.value[0].get("hitsContainers") if gone.value else []) for h in c.get("hits", [])]
    ctx.check("...and no longer returns the deleted file", gone.status == 200 and victim.get("id") not in gone_hits, gone)
