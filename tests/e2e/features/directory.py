"""Microsoft Entra directory through Microsoft Graph: users (query options, advanced queries, alternate keys, lifecycle
with mailbox/OneDrive/To Do/presence provisioning), manager chain, groups (CRUD, members/owners $ref, memberOf,
checkMemberGroups/getMemberGroups), directory delta, getByIds, organization/domains, profile photo, and permission
negatives with never-consented clients. Cross-feature: a new user signs in and receives mail, group membership drives
Teams access."""
import secrets
import time

from harness import GRAPH, ENGINEERS_GROUP, PUBLIC_CLIENT, SALES_TEAM, TENANT, USERS, Api, jwt_claims

NAME = "directory"
TITLE = "Directory: users, groups, membership, manager, advanced queries, delta, provisioning, permissions"

EVENTUAL = {"ConsistencyLevel": "eventual"}
BASIC_PROPERTIES = {"displayName", "givenName", "id", "mail", "photo", "securityIdentifier", "surname", "userPrincipalName"}


def fresh_client(ctx, admin, label):
    """A public client nobody has consented to yet (Entra v2 tokens carry every scope already consented per client)."""
    created = admin.post("/applications", {"displayName": f"e2e directory {label} {ctx.marker}", "isFallbackPublicClient": True,
                                           "publicClient": {"redirectUris": ["http://localhost"]}})
    return created.get("appId")


def ropc(ctx, client_id, upn, scopes, password=None):
    return ctx.token_request({"client_id": client_id, "grant_type": "password", "username": upn, "password": password or ctx.password,
                              "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})


def ids(items):
    return {x.get("id") for x in items}


def run(ctx):
    megan_id, adele_id, alex_id, diego_id, lynne_id = (USERS[u][0] for u in ("megan", "adele", "alex", "diego", "lynne"))
    megan = ctx.user("megan", ["User.ReadWrite.All", "Group.ReadWrite.All", "Directory.ReadWrite.All", "Mail.Send", "Mail.Read",
                               "Files.Read.All", "Application.ReadWrite.All"])
    seeded = set(USERS[u][0] for u in USERS)

    # ------------------------------------------------------------------ /me and query options on /users
    ctx.expect(megan.get("/me"), 200, "GET /me: the signed-in user, no secrets (passwordProfile/_password) exposed",
                    lambda r: r.get("id") == megan_id and r.get("userPrincipalName") == "megan@contoso.com"
                    and "passwordProfile" not in r.json and not any(k.startswith("_") for k in r.json))
    ctx.expect(megan.get("/me?$select=displayName,jobTitle"), 200, "$select on /me: only the selected properties (+ id), context names them",
               lambda r: set(k for k in r.json if not k.startswith("@")) <= {"id", "displayName", "jobTitle"}
               and r.get("jobTitle") == "Marketing Manager" and "(displayName,jobTitle)" in r.get("@odata.context", ""))
    ctx.expect(megan.get("/users?$filter=startswith(displayName,'A')&$select=displayName"), 200,
               "$filter startswith(displayName,'A'): Adele and Alex",
               lambda r: {adele_id, alex_id} <= ids(r.value) and all(u.get("displayName", "").startswith("A") for u in r.value))
    page = megan.get("/users?$orderby=displayName desc&$top=2&$select=displayName")
    ctx.expect(page, 200, "$orderby desc + $top=2: two users and an @odata.nextLink",
               lambda r: len(r.value) == 2 and r.get("@odata.nextLink") and r.value[0]["displayName"] >= r.value[1]["displayName"])
    _, everyone = megan.all("/users?$orderby=displayName desc&$top=2&$select=displayName")
    names = [u.get("displayName", "") for u in everyone]
    ctx.check("following nextLink pages through every user, still ordered desc, no duplicates",
              seeded <= ids(everyone) and names == sorted(names, key=str.lower, reverse=True) and len(names) == len(ids(everyone)), names)
    ctx.expect(megan.get("/users(userPrincipalName='adele@contoso.com')?$select=id,mail"), 200,
               "alternate key users(userPrincipalName='...') resolves Adele", lambda r: r.get("id") == adele_id)
    ctx.expect(megan.get("/users/adele@contoso.com?$select=id"), 200, "/users/{userPrincipalName} resolves Adele", lambda r: r.get("id") == adele_id)
    ctx.expect(megan.get("/users/00000000-0000-0000-0000-0000000000aa"), 404, "unknown user -> 404 Request_ResourceNotFound",
               lambda r: r.error.get("code") == "Request_ResourceNotFound")

    # ------------------------------------------------------------------ advanced queries (ConsistencyLevel: eventual)
    ctx.expect(megan.get('/users?$search="displayName:Meg"'), 400, "$search on users WITHOUT ConsistencyLevel -> 400 Request_UnsupportedQuery",
               lambda r: r.error.get("code") == "Request_UnsupportedQuery" and "ConsistencyLevel" in r.error.get("message", ""))
    ctx.expect(megan.get('/users?$search="displayName:Meg"&$select=displayName', headers=EVENTUAL), 200,
               "$search displayName:Meg with ConsistencyLevel: eventual -> only Megan (word-prefix match)", lambda r: ids(r.value) == {megan_id})
    ctx.expect(megan.get('/users?$search="department:Retail"&$count=true&$select=displayName,department', headers=EVENTUAL), 200,
               "$search department:Retail + $count -> Adele and Lynne, @odata.count 2",
               lambda r: ids(r.value) == {adele_id, lynne_id} and r.get("@odata.count") == 2)
    total = len(ids(everyone))
    ctx.expect(megan.get("/users/$count"), 400, "/users/$count without ConsistencyLevel -> 400 Request_BadRequest ($count not supported)",
               lambda r: r.error.get("code") == "Request_BadRequest")
    ctx.expect(megan.get("/users/$count", headers=EVENTUAL), 200, "/users/$count with ConsistencyLevel: eventual -> plain-text count",
               lambda r: r.text.strip() == str(total))
    ctx.expect(megan.get("/users?$count=true&$top=1&$select=id"), 200,
               "$count=true without ConsistencyLevel is silently ignored on directory objects (no @odata.count)",
               lambda r: "@odata.count" not in r.json)
    ctx.expect(megan.get("/users?$count=true&$top=1&$select=id", headers=EVENTUAL), 200, "$count=true with ConsistencyLevel -> @odata.count",
               lambda r: r.get("@odata.count") == total)
    ctx.expect(megan.get('/me/messages?$search="budget"&$select=subject'), 200,
               "$search on mail needs no ConsistencyLevel (the directory rule does not leak to Outlook)",
               lambda r: any("budget" in m.get("subject", "").lower() for m in r.value))

    # ------------------------------------------------------------------ manager chain
    ctx.expect(megan.get(f"/users/{adele_id}/manager?$select=id,displayName"), 200, "Adele's manager is Megan",
               lambda r: r.get("id") == megan_id)
    ctx.expect(megan.get(f"/users/{adele_id}/manager"), 200, "manager is a directoryObject: @odata.context ...$metadata#directoryObjects/$entity, @odata.type user",
               lambda r: r.get("@odata.context", "").endswith("/$metadata#directoryObjects/$entity") and r.get("@odata.type") == "#microsoft.graph.user")
    ctx.expect(megan.get(f"/users/{adele_id}?$select=displayName&$expand=manager($select=displayName)"), 200,
               "$expand=manager on a user inlines the manager (user-list-manager)",
               lambda r: (r.get("manager") or {}).get("id") == megan_id and (r.get("manager") or {}).get("displayName") == "Megan Bowen")
    ctx.expect(megan.get("/me/manager"), 404, "Megan has no manager -> 404 Request_ResourceNotFound",
               lambda r: r.error.get("code") == "Request_ResourceNotFound")
    ctx.expect(megan.get("/me/directReports?$select=displayName"), 200, "Megan's directReports: Adele and Alex (@odata.context ...#directoryObjects)",
               lambda r: ids(r.value) == {adele_id, alex_id} and r.get("@odata.context", "").split("$metadata#")[-1].startswith("directoryObjects"))
    ctx.expect(megan.get(f"/users/{adele_id}/memberOf"), 200, "memberOf: @odata.context ...#directoryObjects, items typed",
               lambda r: r.get("@odata.context", "").endswith("/$metadata#directoryObjects")
               and all(g.get("@odata.type") == "#microsoft.graph.group" for g in r.value))
    ctx.expect(megan.get(f"/users/{adele_id}/transitiveMemberOf"), 200, "transitiveMemberOf: @odata.context ...#directoryObjects, items typed",
               lambda r: r.get("@odata.context", "").endswith("/$metadata#directoryObjects")
               and all(g.get("@odata.type", "").startswith("#microsoft.graph.") for g in r.value))
    original_manager = (megan.get(f"/users/{lynne_id}/manager?$select=id").json or {}).get("id")
    put = megan.put(f"/users/{lynne_id}/manager/$ref", {"@odata.id": f"{GRAPH}/users/{megan_id}"})
    ctx.check("PUT /users/{lynne}/manager/$ref (Megan) -> 204 and Megan's directReports now include Lynne",
              put.status == 204 and lynne_id in ids(megan.get("/me/directReports").value), repr(put))
    removed = megan.delete(f"/users/{lynne_id}/manager/$ref")
    ctx.check("DELETE /users/{lynne}/manager/$ref -> 204 and Lynne has no manager", removed.status == 204
              and megan.get(f"/users/{lynne_id}/manager").status == 404, repr(removed))
    ctx.expect(megan.delete(f"/users/{lynne_id}/manager/$ref"), 404, "DELETE manager/$ref when no manager is set -> 404 Request_ResourceNotFound",
               lambda r: r.error.get("code") == "Request_ResourceNotFound")
    # Restore the seeded org chart for the modules that follow.
    if original_manager:
        ctx.expect(megan.put(f"/users/{lynne_id}/manager/$ref", {"@odata.id": f"{GRAPH}/users/{original_manager}"}), 204,
                   "PUT manager/$ref restores Lynne's seeded manager")

    # ------------------------------------------------------------------ user lifecycle: provisioning across workloads
    _, users_delta = megan.delta("/users/delta?$select=displayName,jobTitle")
    ctx.check("users/delta initial round ends with an @odata.deltaLink", bool(users_delta), users_delta)
    qualified_items, qualified_link = megan.delta("/users/microsoft.graph.delta()?$select=displayName")
    ctx.check("namespace-qualified bound function /users/microsoft.graph.delta() works like /users/delta (every user + deltaLink)",
              qualified_items is not None and seeded <= ids(qualified_items) and bool(qualified_link), qualified_link)
    upn = f"e2e.dir.{ctx.marker}@contoso.com"
    password = f"E2e-{secrets.token_urlsafe(12)}!"
    body = {"accountEnabled": True, "displayName": f"E2E Directory {ctx.marker}", "mailNickname": f"e2edir{ctx.marker}",
            "userPrincipalName": upn, "passwordProfile": {"forceChangePasswordNextSignIn": False, "password": password}}
    ctx.expect(megan.post("/users", dict(body, userPrincipalName=f"e2e.{ctx.marker}@fabrikam.example")), 400,
               "create user with an unverified UPN domain -> 400 Request_BadRequest", lambda r: r.error.get("code") == "Request_BadRequest")
    ctx.expect(megan.post("/users", {k: v for k, v in body.items() if k != "passwordProfile"}), 400,
               "create user without passwordProfile -> 400 Request_BadRequest")
    created = ctx.expect(megan.post("/users", body), 201, "POST /users -> 201 with the user, password never echoed",
                         lambda r: r.get("userPrincipalName") == upn and r.get("id") and "passwordProfile" not in r.json
                         and "password" not in r.text)
    new_id = created.get("id")
    ctx.expect(megan.post("/users", body), 400, "duplicate userPrincipalName -> 400 Request_BadRequest",
               lambda r: "already exists" in r.error.get("message", ""))
    token = ropc(ctx, PUBLIC_CLIENT, upn, ["User.Read", "Mail.Read", "Files.Read", "Tasks.Read", "Presence.Read"], password)
    ctx.expect(token, 200, "the new user signs in (ROPC) with the passwordProfile password",
               lambda r: jwt_claims(r.get("access_token", "")).get("oid") == new_id)
    newbie = Api(ctx, token.get("access_token"))
    ctx.expect(newbie.get("/me?$select=userPrincipalName"), 200, "new user's /me", lambda r: r.get("userPrincipalName") == upn)
    ctx.expect(newbie.get("/me/mailFolders?$select=displayName"), 200, "new user got a provisioned mailbox (Inbox, Sent Items, ...)",
               lambda r: {"Inbox", "Sent Items", "Drafts"} <= {f.get("displayName") for f in r.value})
    ctx.expect(newbie.get("/me/drive"), 200, "new user got a OneDrive (driveType business, owner = the user)",
               lambda r: r.get("driveType") == "business" and (r.get("owner") or {}).get("user", {}).get("id") == new_id)
    ctx.expect(newbie.get("/me/todo/lists"), 200, "new user got the default To Do list",
               lambda r: any(x.get("wellknownListName") == "defaultList" for x in r.value))
    ctx.expect(newbie.get("/me/presence"), 200, "new user has Teams presence (Available)", lambda r: r.get("availability") == "Available")
    subject = f"Welcome aboard {ctx.marker}"
    ctx.expect(megan.post("/me/sendMail", {"message": {"subject": subject, "body": {"contentType": "text", "content": "Hi and welcome."},
                                                       "toRecipients": [{"emailAddress": {"address": upn}}]}}), 202,
               "Megan mails the new user (sendMail -> 202)")
    inbox = []
    for _ in range(10):
        inbox = newbie.get(f"/me/mailFolders/inbox/messages?$filter=subject eq '{subject}'&$select=subject,from").value
        if inbox:
            break
        time.sleep(0.3)
    ctx.check("the mail lands in the new user's Inbox from Megan", len(inbox) == 1 and
              inbox[0].get("from", {}).get("emailAddress", {}).get("address") == "megan@contoso.com", inbox)
    ctx.expect(megan.patch(f"/users/{new_id}", {"jobTitle": "Field Engineer", "department": "Engineering"}), 204,
               "PATCH /users/{id} -> 204 No Content")
    ctx.expect(megan.get(f"/users/{new_id}?$select=jobTitle,department"), 200, "the update persisted",
               lambda r: r.get("jobTitle") == "Field Engineer" and r.get("department") == "Engineering")
    round2, users_delta2 = megan.delta(users_delta) if users_delta else (None, None)
    ctx.check("users/delta with the deltaLink returns the new user (with its update) and not unchanged users",
              round2 is not None and any(u.get("id") == new_id and u.get("jobTitle") == "Field Engineer" for u in round2)
              and diego_id not in ids(round2) and bool(users_delta2), round2)
    ctx.expect(megan.post(f"/groups/{ENGINEERS_GROUP}/members/$ref", {"@odata.id": f"{GRAPH}/directoryObjects/{new_id}"}), 204,
               "add the new user to Contoso Engineers (members/$ref -> 204)")
    ctx.expect(megan.get(f"/users/{new_id}/memberOf"), 200, "memberOf lists Contoso Engineers as #microsoft.graph.group",
               lambda r: any(g.get("id") == ENGINEERS_GROUP and g.get("@odata.type") == "#microsoft.graph.group" for g in r.value))
    ctx.expect(megan.delete(f"/users/{new_id}"), 204, "DELETE /users/{id} -> 204")
    ctx.expect(megan.get(f"/users/{new_id}"), 404, "deleted user -> 404 Request_ResourceNotFound",
               lambda r: r.error.get("code") == "Request_ResourceNotFound")
    ctx.expect(ropc(ctx, PUBLIC_CLIENT, upn, ["User.Read"], password), 400, "deleted user can no longer sign in (invalid_grant)",
               lambda r: r.get("error") == "invalid_grant")
    ctx.expect(megan.get(f"/groups/{ENGINEERS_GROUP}/members?$select=id"), 200, "deletion removed the user from group membership",
               lambda r: new_id not in ids(r.value) and {alex_id, lynne_id} <= ids(r.value))
    ctx.expect(ctx.app().get(f"/users/{new_id}/messages?$top=1"), 404, "the deleted user's mailbox is gone (app Mail.Read -> 404)")
    round3, _ = megan.delta(users_delta2) if users_delta2 else (None, None)
    ctx.check("users/delta after the delete reports the user as @removed", round3 is not None and any(
        u.get("id") == new_id and "@removed" in u for u in round3), round3)

    # ------------------------------------------------------------------ groups: CRUD, members/owners references
    _, groups_delta = megan.delta("/groups/delta?$select=displayName,description")
    nick = f"e2eproj{ctx.marker}"
    unified = ctx.expect(megan.post("/groups", {
        "displayName": f"E2E Project {ctx.marker}", "description": "Project room", "groupTypes": ["Unified"], "mailEnabled": True,
        "mailNickname": nick, "securityEnabled": False, "visibility": "Private",
        "owners@odata.bind": [f"{GRAPH}/users/{megan_id}"], "members@odata.bind": [f"{GRAPH}/users/{diego_id}", f"{GRAPH}/users('{alex_id}')"]}),
        201, "create a Microsoft 365 group with owners@odata.bind/members@odata.bind -> 201",
        lambda r: r.get("groupTypes") == ["Unified"] and r.get("mail", "").startswith(nick + "@") and "members@odata.bind" not in r.json)
    gid = unified.get("id")
    ctx.expect(megan.get(f"/groups/{gid}/members?$select=displayName"), 200, "members came from members@odata.bind (both URL forms)",
               lambda r: ids(r.value) == {diego_id, alex_id})
    ctx.expect(megan.get(f"/groups/{gid}/owners?$select=displayName"), 200, "owners came from owners@odata.bind", lambda r: ids(r.value) == {megan_id})
    ctx.expect(megan.get(f"/groups/{gid}/drive"), 200, "a Microsoft 365 group gets a document library (Files cross-feature)",
               lambda r: r.get("driveType") == "documentLibrary")
    security = ctx.expect(megan.post("/groups", {"displayName": f"E2E Security {ctx.marker}", "mailEnabled": False,
                                                  "mailNickname": f"e2esec{ctx.marker}", "securityEnabled": True}), 201,
                          "create a security group without owners -> 201")
    sid = security.get("id")
    ctx.expect(megan.get(f"/groups/{sid}/owners?$select=id"), 200, "delegated creator became the owner (no owners were specified)",
               lambda r: ids(r.value) == {megan_id})
    ctx.expect(megan.get(f"/groups?$filter=displayName eq 'E2E Project {ctx.marker}'&$select=id,displayName"), 200,
               "$filter displayName eq finds the new group", lambda r: ids(r.value) == {gid})
    ref = {"@odata.id": f"{GRAPH}/directoryObjects/{lynne_id}"}
    ctx.expect(megan.post(f"/groups/{gid}/members/$ref", ref), 204, "POST members/$ref (Lynne) -> 204")
    ctx.expect(megan.post(f"/groups/{gid}/members/$ref", ref), 400, "adding the same member again -> 400 'already exist'",
               lambda r: r.error.get("code") == "Request_BadRequest" and "already exist" in r.error.get("message", ""))
    ctx.expect(megan.post(f"/groups/{gid}/members/$ref", {"@odata.id": f"{GRAPH}/directoryObjects/00000000-0000-0000-0000-0000000000bb"}),
               404, "adding a non-existent object -> 404 Request_ResourceNotFound", lambda r: r.error.get("code") == "Request_ResourceNotFound")
    ctx.expect(megan.delete(f"/groups/{gid}/members/{diego_id}/$ref"), 204, "DELETE members/{diego}/$ref -> 204")
    ctx.expect(megan.get(f"/groups/{gid}/members?$select=id"), 200, "members now Alex and Lynne", lambda r: ids(r.value) == {alex_id, lynne_id})
    ctx.expect(megan.get(f"/users/{diego_id}"), 200, "removing the member reference did not delete the user")
    ctx.expect(megan.post(f"/groups/{gid}/owners/$ref", {"@odata.id": f"{GRAPH}/users/{adele_id}"}), 204, "POST owners/$ref (Adele) -> 204")
    ctx.expect(megan.delete(f"/groups/{gid}/owners/{adele_id}/$ref"), 204, "DELETE owners/{adele}/$ref -> 204")
    ctx.expect(megan.get(f"/groups/{gid}/owners?$select=id"), 200, "owners back to Megan only", lambda r: ids(r.value) == {megan_id})
    ctx.expect(megan.patch(f"/groups/{gid}", {"description": "Project room (renamed)"}), 204, "PATCH /groups/{id} -> 204 No Content")
    round_g, _ = megan.delta(groups_delta) if groups_delta else (None, None)
    ctx.check("groups/delta reports both new groups with the updated description", round_g is not None
              and any(g.get("id") == gid and g.get("description") == "Project room (renamed)" for g in round_g)
              and sid in ids(round_g) and ENGINEERS_GROUP not in ids(round_g), round_g)
    ctx.expect(megan.get(f"/users/{lynne_id}/memberOf?$select=id,displayName"), 200, "Lynne's memberOf: Engineers and the new group",
               lambda r: {ENGINEERS_GROUP, gid} <= ids(r.value))
    ctx.expect(megan.post(f"/users/{lynne_id}/checkMemberGroups", {"groupIds": [gid, sid, SALES_TEAM]}), 200,
               "checkMemberGroups returns only the groups Lynne belongs to", lambda r: r.value == [gid])
    ctx.expect(megan.post(f"/users/{alex_id}/getMemberGroups", {"securityEnabledOnly": True}), 200,
               "getMemberGroups(securityEnabledOnly) -> Engineers only, not the Microsoft 365 groups",
               lambda r: ENGINEERS_GROUP in r.value and SALES_TEAM not in r.value and gid not in r.value)
    ctx.expect(megan.post(f"/users/{alex_id}/getMemberGroups", {"securityEnabledOnly": False}), 200,
               "getMemberGroups(all) -> Engineers, Sales and Marketing and the new group",
               lambda r: {ENGINEERS_GROUP, SALES_TEAM, gid} <= set(r.value))
    ctx.expect(megan.post("/directoryObjects/getByIds", {"ids": [alex_id, ENGINEERS_GROUP, gid], "types": ["user", "group"]}), 200,
               "directoryObjects/getByIds returns users and groups with @odata.type",
               lambda r: {(x.get("id"), x.get("@odata.type")) for x in r.value} == {
                   (alex_id, "#microsoft.graph.user"), (ENGINEERS_GROUP, "#microsoft.graph.group"), (gid, "#microsoft.graph.group")})
    ctx.expect(megan.post("/directoryObjects/getByIds", {"ids": [alex_id, ENGINEERS_GROUP], "types": ["group"]}), 200,
               "getByIds honours types (group only)", lambda r: ids(r.value) == {ENGINEERS_GROUP})
    ctx.expect(megan.get(f"/groups/{gid}/members/$count"), 400, "/groups/{id}/members/$count without ConsistencyLevel -> 400")
    ctx.expect(megan.get(f"/groups/{gid}/members/$count", headers=EVENTUAL), 200, "with ConsistencyLevel -> 2", lambda r: r.text.strip() == "2")
    ctx.expect(megan.delete(f"/groups/{gid}"), 204, "DELETE the Microsoft 365 group -> 204")
    ctx.expect(megan.delete(f"/groups/{sid}"), 204, "DELETE the security group -> 204")
    ctx.expect(megan.get(f"/groups/{gid}"), 404, "deleted group -> 404 Request_ResourceNotFound", lambda r: r.error.get("code") == "Request_ResourceNotFound")
    ctx.expect(megan.get(f"/users/{lynne_id}/memberOf?$select=id"), 200, "Lynne's memberOf no longer lists the deleted group",
               lambda r: gid not in ids(r.value) and ENGINEERS_GROUP in ids(r.value))

    # ------------------------------------------------------------------ group membership drives Teams access
    diego = ctx.user("diego", ["User.Read", "Team.ReadBasic.All", "Channel.ReadBasic.All"])
    ctx.expect(diego.get(f"/teams/{SALES_TEAM}/channels"), 403, "Diego (not in Sales and Marketing) cannot list its channels")
    ctx.expect(megan.post(f"/groups/{SALES_TEAM}/members/$ref", {"@odata.id": f"{GRAPH}/directoryObjects/{diego_id}"}), 204,
               "Megan adds Diego to the team's Microsoft 365 group")
    ctx.expect(diego.get(f"/teams/{SALES_TEAM}/channels"), 200, "now Diego lists the channels (General, Q4 Planning)",
               lambda r: {"General", "Q4 Planning"} <= {c.get("displayName") for c in r.value})
    ctx.expect(diego.get("/me/joinedTeams"), 200, "and /me/joinedTeams includes Sales and Marketing", lambda r: SALES_TEAM in ids(r.value))
    ctx.expect(megan.delete(f"/groups/{SALES_TEAM}/members/{diego_id}/$ref"), 204, "Megan removes Diego from the group again")
    ctx.expect(diego.get(f"/teams/{SALES_TEAM}/channels"), 403, "Diego is locked out again (403)")

    # ------------------------------------------------------------------ organization, domains, photo, licenses
    ctx.expect(megan.get("/organization"), 200, "organization: the tenant with its verified domains",
               lambda r: r.value and r.value[0].get("id") == TENANT and any(d.get("name") == "contoso.com" and d.get("isDefault")
                                                                         for d in r.value[0].get("verifiedDomains", [])))
    ctx.expect(megan.get("/domains"), 200, "domains: contoso.com is the verified default",
               lambda r: any(d.get("id") == "contoso.com" and d.get("isDefault") and d.get("isVerified") for d in r.value))
    ctx.expect(megan.get("/me/licenseDetails"), 200, "licenseDetails is a collection", lambda r: isinstance(r.get("value"), list))
    ctx.expect(megan.get("/me/photo"), 404, "no photo uploaded yet -> 404 ImageNotFound", lambda r: r.error.get("code") == "ImageNotFound")
    jpeg = bytes([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9])
    ctx.expect(megan.put("/me/photo/$value", raw=jpeg, content_type="image/jpeg"), (200, 204), "PUT /me/photo/$value (image/jpeg) -> 200")
    ctx.expect(megan.get("/me/photo"), 200, "photo metadata: @odata.mediaContentType image/jpeg",
               lambda r: r.get("@odata.mediaContentType") == "image/jpeg")
    photo = megan.get("/me/photo/$value")
    ctx.check("GET /me/photo/$value returns the uploaded JPEG bytes unchanged", photo.status == 200
              and photo.headers.get("content-type", "").startswith("image/jpeg") and photo.body == jpeg,
              f"{photo.status} {photo.headers.get('content-type')} {photo.body[:24]!r}")

    # ------------------------------------------------------------------ permissions: never-consented clients
    client = fresh_client(ctx, megan, "user-read")
    narrow = ropc(ctx, client, "alex@contoso.com", ["User.Read"])
    ctx.check("fresh client: token for Alex carries exactly User.Read", jwt_claims(narrow.get("access_token", "")).get("scp") == "User.Read", narrow)
    alex = Api(ctx, narrow.get("access_token"))
    ctx.expect(alex.get("/me"), 200, "User.Read: /me works")
    ctx.expect(alex.get("/organization"), 200, "User.Read: organization is readable (least privileged permission)")
    ctx.expect(alex.get("/users"), 403, "User.Read: listing users -> 403 Authorization_RequestDenied",
               lambda r: r.error.get("code") == "Authorization_RequestDenied")
    ctx.expect(alex.get(f"/users/{megan_id}"), 403, "User.Read: another user's profile -> 403")
    ctx.expect(alex.patch("/me", {"officeLocation": "nope"}), 403, "User.Read: cannot update even their own profile")
    ctx.expect(alex.get(f"/groups/{ENGINEERS_GROUP}/members"), 403, "User.Read: group members -> 403")
    ctx.expect(alex.get("/domains"), 403, "User.Read: domains need Domain.Read.All -> 403")
    basic_client = fresh_client(ctx, megan, "readbasic")
    basic = Api(ctx, ropc(ctx, basic_client, "alex@contoso.com", ["User.ReadBasic.All"]).get("access_token"))
    ctx.expect(basic.get("/users?$select=displayName,mail"), 200, "User.ReadBasic.All: lists users", lambda r: seeded <= ids(r.value))
    ctx.expect(basic.post("/users", body), 403, "User.ReadBasic.All: cannot create users")
    ctx.expect(basic.get(f"/users/{megan_id}"), 200, "User.ReadBasic.All: another user's profile has only basic properties",
               lambda r: set(k for k in r.json if not k.startswith("@")) <= BASIC_PROPERTIES)
    ctx.expect(basic.get("/me/memberOf"), 403, "User.ReadBasic.All: memberOf needs a group/directory permission -> 403")
    app = ctx.app()
    ctx.expect(app.get("/users?$select=displayName&$top=50"), 200, "app (User.Read.All role) lists users", lambda r: seeded <= ids(r.value))
    ctx.expect(app.patch(f"/users/{alex_id}", {"officeLocation": "x"}), 403, "app without User.ReadWrite.All cannot update users")
    ctx.expect(app.get("/groups"), 403, "app without a group role cannot list groups")
