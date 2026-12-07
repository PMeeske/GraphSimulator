"""Planner, Microsoft To Do and OneNote through Microsoft Graph: plans/buckets/tasks/details with ETag concurrency
(If-Match, 412, 204 vs Prefer: return=representation), open-type merges (assignments, checklist), group-membership
access, cascades; To Do lists/tasks/checklistItems/linkedResources with delta rounds; OneNote notebooks/sections/pages
created from HTML. Cross-feature: plans live and die with their Microsoft 365 group, Planner work shows up for the
assignee, a OneNote page is linked from a To Do task."""
from harness import GRAPH, SALES_TEAM, USERS, Api, jwt_claims

NAME = "tasks"
TITLE = "Planner (ETags, assignments, details), To Do (lists, tasks, delta), OneNote (HTML pages)"

ASSIGNMENT = {"@odata.type": "#microsoft.graph.plannerAssignment", "orderHint": " !"}


def fresh_token(ctx, admin, label, user, scopes):
    """Token from a public client nobody consented to before, so it carries exactly `scopes`."""
    app = admin.post("/applications", {"displayName": f"e2e tasks {label} {ctx.marker}", "isFallbackPublicClient": True,
                                       "publicClient": {"redirectUris": ["http://localhost"]}})
    r = ctx.token_request({"client_id": app.get("appId"), "grant_type": "password", "username": USERS[user][1], "password": ctx.password,
                           "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})
    return Api(ctx, r.get("access_token"))


def ids(items):
    return {x.get("id") for x in items}


def etag_of(api, path):
    return api.get(path).get("@odata.etag")


def run(ctx):
    megan_id, alex_id = USERS["megan"][0], USERS["alex"][0]
    megan = ctx.user("megan", ["Tasks.ReadWrite", "Group.ReadWrite.All", "Notes.ReadWrite", "Application.ReadWrite.All"])
    alex = ctx.user("alex", ["Tasks.ReadWrite"])
    diego = ctx.user("diego", ["Tasks.ReadWrite"])

    # ================================================================== Planner
    plans = ctx.expect(megan.get(f"/groups/{SALES_TEAM}/planner/plans"), 200, "the Sales and Marketing group has the 'Q4 Campaign' plan",
                       lambda r: any(p.get("title") == "Q4 Campaign" for p in r.value))
    q4 = next((p for p in plans.value if p.get("title") == "Q4 Campaign"), {})
    ctx.expect(alex.get("/me/planner/tasks"), 200, "Alex's /me/planner/tasks has the seeded 'Draft social media plan'",
               lambda r: any(t.get("title") == "Draft social media plan" and t.get("planId") == q4.get("id") for t in r.value))
    ctx.expect(megan.get("/me/planner/plans"), 200, "/me/planner/plans includes the plan of Megan's group", lambda r: q4.get("id") in ids(r.value))

    created = ctx.expect(megan.post("/planner/plans", {"container": {"url": f"{GRAPH}/groups/{SALES_TEAM}"}, "title": f"Launch {ctx.marker}"}),
                         201, "create a plan in the group (container.url) -> 201 with containerId, createdBy and @odata.etag",
                         lambda r: r.get("container", {}).get("containerId") == SALES_TEAM and r.get("container", {}).get("type") == "group"
                         and r.get("createdBy", {}).get("user", {}).get("id") == megan_id and r.get("@odata.etag", "").startswith('W/"'))
    pid = created.get("id")
    details = megan.get(f"/planner/plans/{pid}/details")
    ctx.expect(details, 200, "plan details exist with their own ETag", lambda r: r.get("@odata.etag") and "categoryDescriptions" in r.json)
    ctx.expect(megan.patch(f"/planner/plans/{pid}/details", {"categoryDescriptions": {"category1": "Retail", "category2": "Digital"}},
                           headers={"If-Match": details.get("@odata.etag"), "Prefer": "return=representation"}), 200,
               "PATCH plan details with If-Match + Prefer: return=representation -> 200 with the update",
               lambda r: r.get("categoryDescriptions", {}).get("category1") == "Retail")

    bucket = ctx.expect(megan.post("/planner/buckets", {"name": "Backlog", "planId": pid, "orderHint": " !"}), 201, "create a bucket -> 201",
                        lambda r: r.get("planId") == pid and r.get("@odata.etag"))
    bid, bucket_etag = bucket.get("id"), bucket.get("@odata.etag")
    ctx.expect(megan.patch(f"/planner/buckets/{bid}", {"name": "Ready"}), 412, "PATCH bucket without If-Match -> 412 PreconditionFailed",
               lambda r: "If-Match" in r.error.get("message", ""))
    ctx.expect(megan.patch(f"/planner/buckets/{bid}", {"name": "Ready"}, headers={"If-Match": 'W/"stale-etag"'}), 412,
               "PATCH bucket with a wrong ETag -> 412")
    ctx.expect(megan.patch(f"/planner/buckets/{bid}", {"name": "Ready"}, headers={"If-Match": bucket_etag}), 204,
               "PATCH bucket with the current ETag -> 204 No Content")
    renamed = megan.get(f"/planner/buckets/{bid}")
    ctx.check("the bucket was renamed and got a new ETag", renamed.get("name") == "Ready" and renamed.get("@odata.etag") != bucket_etag, renamed)
    ctx.expect(megan.patch(f"/planner/buckets/{bid}", {"name": "Again"}, headers={"If-Match": bucket_etag}), 412,
               "reusing the old ETag after a successful update -> 412 (optimistic concurrency)")

    other_bucket = megan.post("/planner/buckets", {"name": "Q4 extra", "planId": q4.get("id")})
    ctx.expect(megan.post("/planner/tasks", {"planId": pid, "bucketId": other_bucket.get("id"), "title": "wrong bucket"}), 400,
               "a task in a bucket of another plan -> 400")
    task = ctx.expect(megan.post("/planner/tasks", {"planId": pid, "bucketId": bid, "title": f"Store signage {ctx.marker}",
                                                    "dueDateTime": "2027-01-10T17:00:00Z", "assignments": {alex_id: ASSIGNMENT}}),
                      201, "create a task assigned to Alex -> 201; the assignment is stamped assignedBy Megan",
                      lambda r: r.get("assignments", {}).get(alex_id, {}).get("assignedBy", {}).get("user", {}).get("id") == megan_id
                      and r.get("assignments", {}).get(alex_id, {}).get("assignedDateTime") and r.get("percentComplete") == 0)
    tid = task.get("id")
    first_etag = task.get("@odata.etag")
    ctx.expect(alex.get("/me/planner/tasks"), 200, "the assignee sees it in /me/planner/tasks", lambda r: tid in ids(r.value))
    ctx.expect(megan.get(f"/planner/buckets/{bid}/tasks"), 200, "bucket tasks list it", lambda r: ids(r.value) == {tid})
    both = megan.patch(f"/planner/tasks/{tid}", {"assignments": {megan_id: ASSIGNMENT}},
                       headers={"If-Match": first_etag, "Prefer": "return=representation"})
    ctx.expect(both, 200, "PATCH assignments (add Megan) with Prefer: return=representation -> 200; Alex stays assigned (open-type merge)",
               lambda r: set(r.get("assignments", {})) == {alex_id, megan_id})
    ctx.expect(megan.patch(f"/planner/tasks/{tid}", {"assignments": {alex_id: None}}, headers={"If-Match": both.get("@odata.etag")}), 204,
               "PATCH assignments {alex: null} -> 204 (unassign)")
    ctx.expect(megan.get(f"/planner/tasks/{tid}"), 200, "only Megan is assigned now", lambda r: set(r.get("assignments", {})) == {megan_id})
    ctx.expect(alex.get("/me/planner/tasks"), 200, "and the task left Alex's /me/planner/tasks", lambda r: tid not in ids(r.value))
    ctx.expect(megan.patch(f"/planner/tasks/{tid}", {"percentComplete": 100}, headers={"If-Match": first_etag}), 412,
               "the very first ETag is stale by now -> 412")
    ctx.expect(megan.patch(f"/planner/tasks/{tid}", {"percentComplete": 100}, headers={"If-Match": etag_of(megan, f"/planner/tasks/{tid}")}), 204,
               "complete the task (percentComplete 100) -> 204")
    ctx.expect(megan.get(f"/planner/tasks/{tid}"), 200, "completedDateTime and completedBy are set",
               lambda r: r.get("completedDateTime") and r.get("completedBy", {}).get("user", {}).get("id") == megan_id)

    tdetails = ctx.expect(megan.get(f"/planner/tasks/{tid}/details"), 200, "task details exist (empty checklist, ETag)",
                          lambda r: r.get("checklist") == {} and r.get("@odata.etag"))
    ctx.expect(megan.patch(f"/planner/tasks/{tid}/details", {"description": "Print and ship signage to 40 stores"}), 412,
               "PATCH details without If-Match -> 412")
    item_id = "95e27074-6c4a-447a-aa24-9d718a0b86fa"
    ctx.expect(megan.patch(f"/planner/tasks/{tid}/details", {
        "description": "Print and ship signage to 40 stores", "previewType": "checklist",
        "checklist": {item_id: {"@odata.type": "microsoft.graph.plannerChecklistItem", "title": "Order prints", "isChecked": False}},
        "references": {"https%3A//contoso%2Esharepoint%2Ecom/signage%2Edocx": {"@odata.type": "microsoft.graph.plannerExternalReference",
                                                                                  "alias": "Signage spec", "type": "Word"}}},
        headers={"If-Match": tdetails.get("@odata.etag")}), 204, "PATCH details (description, checklist item, reference) -> 204")
    ctx.expect(megan.get(f"/planner/tasks/{tid}"), 200, "the task mirrors its details: hasDescription, 1 active checklist item, 1 reference",
               lambda r: r.get("hasDescription") is True and r.get("checklistItemCount") == 1 and r.get("activeChecklistItemCount") == 1
               and r.get("referenceCount") == 1)
    ctx.expect(megan.patch(f"/planner/tasks/{tid}/details", {"checklist": {item_id: {"@odata.type": "microsoft.graph.plannerChecklistItem", "isChecked": True}}},
                           headers={"If-Match": etag_of(megan, f"/planner/tasks/{tid}/details"), "Prefer": "return=representation"}), 200,
               "check the item (PATCH only isChecked) -> the title is kept (per-key merge), lastModifiedBy stamped",
               lambda r: r.get("checklist", {}).get(item_id, {}).get("title") == "Order prints"
               and r.get("checklist", {}).get(item_id, {}).get("isChecked") is True
               and r.get("checklist", {}).get(item_id, {}).get("lastModifiedBy", {}).get("user", {}).get("id") == megan_id)
    ctx.expect(megan.get(f"/planner/tasks/{tid}"), 200, "activeChecklistItemCount dropped to 0", lambda r: r.get("activeChecklistItemCount") == 0)
    ctx.expect(megan.patch(f"/planner/tasks/{tid}/details", {"description": ""}, headers={"If-Match": etag_of(megan, f"/planner/tasks/{tid}/details")}), 204,
               "PATCH details: description '' -> 204")
    ctx.expect(megan.get(f"/planner/tasks/{tid}"), 200, "an empty description is no description: hasDescription false, the counts stay",
               lambda r: r.get("hasDescription") is False and r.get("checklistItemCount") == 1 and r.get("referenceCount") == 1)

    # ------------------------------------------------------------------ Planner access control
    ctx.expect(diego.get(f"/planner/plans/{pid}"), 403, "Diego (not in the group) cannot read the plan -> 403")
    ctx.expect(diego.get(f"/planner/tasks/{tid}"), 403, "... nor its task")
    ctx.expect(diego.post("/planner/tasks", {"planId": pid, "title": "sneaky"}), 403, "... nor create tasks in it")
    ctx.expect(diego.get(f"/groups/{SALES_TEAM}/planner/plans"), 403, "... nor list the group's plans")
    reader = fresh_token(ctx, megan, "tasks-read", "alex", ["Tasks.Read"])
    ctx.expect(reader.get(f"/planner/tasks/{tid}"), 200, "Tasks.Read (group member): reads the task")
    ctx.expect(reader.patch(f"/planner/tasks/{tid}", {"title": "x"}, headers={"If-Match": etag_of(megan, f"/planner/tasks/{tid}")}), 403,
               "Tasks.Read: PATCH -> 403")
    ctx.expect(ctx.app().get(f"/planner/plans/{pid}"), 403, "app without Tasks.Read.All -> 403")

    ctx.expect(megan.delete(f"/planner/tasks/{tid}"), 412, "DELETE task without If-Match -> 412")
    ctx.expect(megan.delete(f"/planner/tasks/{tid}", headers={"If-Match": etag_of(megan, f"/planner/tasks/{tid}")}), 204, "DELETE task with If-Match -> 204")
    ctx.expect(megan.get(f"/planner/tasks/{tid}"), 404, "the deleted task -> 404")
    ctx.expect(megan.get(f"/planner/tasks/{tid}/details"), 404, "its details went with it -> 404")
    doomed = megan.post("/planner/tasks", {"planId": pid, "bucketId": bid, "title": "in the bucket"})
    ctx.expect(megan.delete(f"/planner/buckets/{bid}", headers={"If-Match": etag_of(megan, f"/planner/buckets/{bid}")}), 204,
               "DELETE the bucket with If-Match -> 204")
    ctx.expect(megan.get(f"/planner/tasks/{doomed.get('id')}"), 404, "deleting a bucket deletes the tasks in it")
    ctx.expect(megan.delete(f"/planner/buckets/{other_bucket.get('id')}", headers={"If-Match": other_bucket.get("@odata.etag")}), 204,
               "clean up the extra Q4 bucket")

    # ------------------------------------------------------------------ cross-feature: a plan lives and dies with its group
    group = megan.post("/groups", {"displayName": f"E2E Planner {ctx.marker}", "groupTypes": ["Unified"], "mailEnabled": True,
                                   "mailNickname": f"e2eplan{ctx.marker}", "securityEnabled": False,
                                   "members@odata.bind": [f"{GRAPH}/users/{alex_id}"]})
    gid = group.get("id")
    gplan = ctx.expect(megan.post("/planner/plans", {"container": {"containerId": gid, "type": "group"}, "title": "Group plan"}), 201,
                       "plan in a brand-new Microsoft 365 group (creator is its owner) -> 201")
    gtask = megan.post("/planner/tasks", {"planId": gplan.get("id"), "title": "Kick-off", "assignments": {alex_id: ASSIGNMENT}})
    ctx.expect(alex.get(f"/groups/{gid}/planner/plans"), 200, "the new member Alex sees the group's plan", lambda r: ids(r.value) == {gplan.get("id")})
    ctx.expect(diego.get(f"/planner/plans/{gplan.get('id')}"), 403, "Diego does not")
    ctx.expect(megan.delete(f"/groups/{gid}"), 204, "delete the group")
    ctx.expect(megan.get(f"/planner/plans/{gplan.get('id')}"), 404, "the group's plan is gone with it")
    ctx.expect(alex.get("/me/planner/tasks"), 200, "and its task left Alex's task list", lambda r: gtask.get("id") not in ids(r.value))
    ctx.expect(megan.delete(f"/planner/plans/{pid}", headers={"If-Match": etag_of(megan, f"/planner/plans/{pid}")}), 204, "DELETE the plan -> 204")

    # ================================================================== Microsoft To Do
    lists = ctx.expect(megan.get("/me/todo/lists"), 200, "To Do: the default 'Tasks' list (wellknownListName defaultList)",
                       lambda r: any(x.get("wellknownListName") == "defaultList" and x.get("displayName") == "Tasks" for x in r.value))
    default = next((x for x in lists.value if x.get("wellknownListName") == "defaultList"), {})
    ctx.expect(megan.get(f"/me/todo/lists/{default.get('id')}/tasks?$filter=importance eq 'high'"), 200,
               "the seeded high-importance task is in the default list",
               lambda r: any(t.get("title") == "Approve retail launch budget change" for t in r.value))
    _, lists_delta = megan.delta("/me/todo/lists/delta")
    ctx.check("todo lists delta: first round ends with a deltaLink", bool(lists_delta), lists_delta)
    tlist = ctx.expect(megan.post("/me/todo/lists", {"displayName": f"Launch prep {ctx.marker}"}), 201, "create a list -> 201 (owned, not shared)",
                       lambda r: r.get("isOwner") is True and r.get("isShared") is False and r.get("wellknownListName") == "none")
    lid = tlist.get("id")
    ctx.expect(megan.patch(f"/me/todo/lists/{lid}", {"displayName": f"Launch prep {ctx.marker} (EMEA)"}), 200, "rename the list -> 200",
               lambda r: r.get("displayName", "").endswith("(EMEA)"))
    todo = ctx.expect(megan.post(f"/me/todo/lists/{lid}/tasks", {
        "title": "Book the Seattle venue", "importance": "high", "body": {"contentType": "text", "content": "Flagship store, 200 guests"},
        "dueDateTime": {"dateTime": "2027-01-05T17:00:00.0000000", "timeZone": "UTC"}}), 201, "create a To Do task -> 201 notStarted",
        lambda r: r.get("status") == "notStarted" and r.get("importance") == "high" and r.get("createdDateTime"))
    todo_id = todo.get("id")
    ctx.expect(megan.post(f"/me/todo/lists/{lid}/tasks", {"title": "x", "status": "sleeping"}), 400, "invalid status value -> 400")
    _, tasks_delta = megan.delta(f"/me/todo/lists/{lid}/tasks/delta")
    ctx.check("tasks delta: first round ends with a deltaLink", bool(tasks_delta), tasks_delta)
    for name in ("Call the venue", "Sign the contract"):
        megan.post(f"/me/todo/lists/{lid}/tasks/{todo_id}/checklistItems", {"displayName": name})
    checklist = megan.get(f"/me/todo/lists/{lid}/tasks/{todo_id}/checklistItems")
    ctx.expect(checklist, 200, "two checklist items, unchecked, in creation order",
               lambda r: [c.get("displayName") for c in r.value] == ["Call the venue", "Sign the contract"]
               and not any(c.get("isChecked") for c in r.value))
    first = (checklist.value or [{}])[0]
    ctx.expect(megan.patch(f"/me/todo/lists/{lid}/tasks/{todo_id}/checklistItems/{first.get('id')}", {"isChecked": True}), 200,
               "check a checklist item -> 200 with checkedDateTime", lambda r: r.get("isChecked") is True and r.get("checkedDateTime"))

    # OneNote page linked from the To Do task (cross-feature), created below in the OneNote section.
    notebook = ctx.expect(megan.post("/me/onenote/notebooks", {"displayName": f"Launch {ctx.marker}"}), 201,
                          "OneNote: create a notebook -> 201 with links and sectionsUrl",
                          lambda r: r.get("links", {}).get("oneNoteWebUrl", {}).get("href") and r.get("sectionsUrl", "").endswith("/sections"))
    nid = notebook.get("id")
    ctx.expect(megan.post("/me/onenote/notebooks", {"displayName": f"Launch {ctx.marker}"}), 409, "a second notebook with the same name -> 409")
    section = ctx.expect(megan.post(f"/me/onenote/notebooks/{nid}/sections", {"displayName": "Venues"}), 201,
                         "create a section in the notebook -> 201 with parentNotebook", lambda r: r.get("parentNotebook", {}).get("id") == nid)
    sid = section.get("id")
    ctx.expect(megan.get(f"/me/onenote/notebooks/{nid}/sections"), 200, "the notebook lists exactly its new section", lambda r: ids(r.value) == {sid})
    ctx.expect(megan.get("/me/onenote/sections"), 200, "/me/onenote/sections spans notebooks (seeded 'Campaign ideas' + 'Venues')",
               lambda r: {"Campaign ideas", "Venues"} <= {s.get("displayName") for s in r.value})
    html = (f"<!DOCTYPE html><html><head><title>Seattle venue {ctx.marker}</title></head>"
            "<body><p>Flagship store, <b>200 guests</b>, drone racing track.</p></body></html>")
    page = ctx.expect(megan.post(f"/me/onenote/sections/{sid}/pages", raw=html.encode(), content_type="text/html"), 201,
                      "create a page from HTML (POST sections/{id}/pages, text/html) -> 201; title from <title>",
                      lambda r: r.get("title") == f"Seattle venue {ctx.marker}" and r.get("contentUrl", "").endswith("/content")
                      and r.get("parentSection", {}).get("id") == sid)
    page_id = page.get("id")
    content = megan.get(f"/me/onenote/pages/{page_id}/content")
    ctx.check("page content comes back as text/html with the body", content.status == 200
              and content.headers.get("content-type", "").startswith("text/html") and "200 guests" in content.text, repr(content))
    ctx.expect(megan.get(f"/me/onenote/sections/{sid}/pages?$select=title"), 200, "the section lists the page", lambda r: ids(r.value) == {page_id})
    ctx.expect(megan.get(f"/me/onenote/pages?$filter=title eq 'Seattle venue {ctx.marker}'&$select=id,title"), 200,
               "/me/onenote/pages finds it by title", lambda r: ids(r.value) == {page_id})
    ctx.expect(megan.post(f"/me/onenote/sections/{sid}/pages", {"title": "json page"}), 400, "a JSON body instead of HTML -> 400")
    ctx.expect(megan.get("/me/onenote/pages?$select=title,id"), 200, "the seeded page is still there",
               lambda r: any(p.get("title") == "Mark 9 launch ideas" for p in r.value))
    seeded = next((p for p in megan.get("/me/onenote/pages?$select=title,id").value if p.get("title") == "Mark 9 launch ideas"), {})
    ctx.expect(megan.get(f"/me/onenote/pages/{seeded.get('id')}/content"), 200, "seeded page content (Drone racing event)",
               lambda r: "Drone racing" in r.text)
    notes_reader = fresh_token(ctx, megan, "notes-read", "megan", ["Notes.Read"])
    ctx.expect(notes_reader.get("/me/onenote/notebooks"), 200, "Notes.Read: lists notebooks")
    ctx.expect(notes_reader.post(f"/me/onenote/sections/{sid}/pages", raw=html.encode(), content_type="text/html"), 403,
               "Notes.Read: cannot create pages -> 403")

    web_url = page.get("links", {}).get("oneNoteWebUrl", {}).get("href")
    ctx.expect(megan.post(f"/me/todo/lists/{lid}/tasks/{todo_id}/linkedResources", {
        "webUrl": web_url, "applicationName": "OneNote", "displayName": page.get("title"), "externalId": page_id}), 201,
        "link the OneNote page from the To Do task (linkedResource) -> 201", lambda r: r.get("webUrl") == web_url and r.get("id"))
    ctx.expect(megan.get(f"/me/todo/lists/{lid}/tasks/{todo_id}/linkedResources"), 200, "the task's linkedResources point at the page",
               lambda r: [x.get("externalId") for x in r.value] == [page_id])
    ctx.expect(megan.patch(f"/me/todo/lists/{lid}/tasks/{todo_id}", {"status": "completed"}), 200,
               "complete the To Do task -> 200 with completedDateTime",
               lambda r: r.get("status") == "completed" and (r.get("completedDateTime") or {}).get("dateTime"))
    changed, tasks_delta2 = megan.delta(tasks_delta) if tasks_delta else (None, None)
    ctx.check("tasks delta round 2 reports the completed task", changed is not None and any(
        t.get("id") == todo_id and t.get("status") == "completed" for t in changed) and bool(tasks_delta2), changed)
    ctx.expect(megan.get(f"/me/todo/lists/{lid}/tasks?$filter=status eq 'completed'&$select=title"), 200,
               "$filter status eq 'completed' finds it", lambda r: ids(r.value) == {todo_id})
    ctx.expect(megan.delete(f"/me/todo/lists/{lid}/tasks/{todo_id}"), 204, "delete the To Do task -> 204")
    gone, _ = megan.delta(tasks_delta2) if tasks_delta2 else (None, None)
    ctx.check("tasks delta round 3 reports it @removed", gone is not None and any(t.get("id") == todo_id and "@removed" in t for t in gone), gone)
    listed, lists_delta2 = megan.delta(lists_delta) if lists_delta else (None, None)
    ctx.check("lists delta round 2 reports the new (renamed) list", listed is not None and any(
        x.get("id") == lid and x.get("displayName", "").endswith("(EMEA)") for x in listed), listed)
    ctx.expect(megan.delete(f"/me/todo/lists/{lid}"), 204, "delete the list -> 204")
    dropped, _ = megan.delta(lists_delta2) if lists_delta2 else (None, None)
    ctx.check("lists delta round 3 reports the list @removed", dropped is not None and any(x.get("id") == lid and "@removed" in x for x in dropped), dropped)

    todo_reader = fresh_token(ctx, megan, "todo-read", "megan", ["Tasks.Read"])
    ctx.check("fresh Tasks.Read token carries only Tasks.Read", jwt_claims(todo_reader.token or "").get("scp") == "Tasks.Read")
    ctx.expect(todo_reader.get("/me/todo/lists"), 200, "Tasks.Read: lists To Do lists")
    ctx.expect(todo_reader.post("/me/todo/lists", {"displayName": "nope"}), 403, "Tasks.Read: cannot create a list -> 403")
    ctx.expect(alex.get(f"/users/{megan_id}/todo/lists"), 403, "Alex (Tasks.ReadWrite) cannot read Megan's To Do (needs Tasks.Read.Shared)")
    ctx.expect(ctx.app().get(f"/users/{megan_id}/todo/lists"), 403, "app without Tasks.Read.All -> 403")
    ctx.expect(megan.delete(f"/me/onenote/pages/{page_id}"), 204, "delete the OneNote page -> 204")
    ctx.expect(megan.get(f"/me/onenote/pages/{page_id}"), 404, "the deleted page -> 404")
