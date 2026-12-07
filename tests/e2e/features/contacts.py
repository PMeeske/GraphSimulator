"""Outlook contacts and People end to end: the default Contacts folder vs. contact folders, OData queries over
contacts, contact delta sync, People relevance (driven by mail traffic and personal contacts) and permissions."""
from harness import Api, USERS

NAME = "contacts"
TITLE = "Contacts & People: folders, queries, delta, relevance from mail, permissions"


def narrow_client(ctx, admin, user, scopes):
    """A delegated token carrying exactly `scopes` (fresh public client: Entra v2 tokens carry every consented scope)."""
    app = admin.post("/applications", {"displayName": f"e2e contacts {ctx.marker} {user} {' '.join(scopes)}", "isFallbackPublicClient": True,
                                       "publicClient": {"redirectUris": ["http://localhost"]}})
    token = ctx.token_request({"client_id": app.get("appId"), "grant_type": "password", "username": USERS[user][1], "password": ctx.password,
                               "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})
    return Api(ctx, token.get("access_token") or "")


def score(people, address):
    return next((s.get("relevanceScore", 0) for p in people for s in p.get("scoredEmailAddresses") or [] if s.get("address") == address), None)


def run(ctx):
    mk = ctx.marker
    adele_id = USERS["adele"][0]
    megan = ctx.user("megan", ["Contacts.ReadWrite", "People.Read", "Mail.ReadWrite", "Mail.Send"])
    admin = ctx.user("megan", ["Application.ReadWrite.All"])

    # ------------------------------------------------------------------ the default Contacts folder
    listed = ctx.expect(megan.get("/me/contacts"), 200, "GET /me/contacts: the seeded contact, context users(...)/contacts",
                        lambda r: any(c.get("displayName") == "Pavel Bansky" for c in r.value) and r.get("@odata.context", "").endswith("/contacts"))
    default_folder = next((c.get("parentFolderId") for c in listed.value if c.get("displayName") == "Pavel Bansky"), None)
    ctx.check("contacts carry the id of the default Contacts folder", default_folder and all(c.get("parentFolderId") == default_folder for c in listed.value),
              [c.get("parentFolderId") for c in listed.value])
    pat = ctx.expect(megan.post("/me/contacts", {"givenName": "Pat", "surname": f"Doe{mk}", "companyName": "Fabrikam", "jobTitle": "Buyer",
                                                 "emailAddresses": [{"address": f"pat.{mk}@fabrikam.com", "name": "Pat Doe"}],
                                                 "businessPhones": ["+1 425 555 0100"]}), 201,
                     "create a contact -> 201 (Location, displayName composed, default folder)",
                     lambda r: r.get("displayName") == f"Pat Doe{mk}" and r.get("parentFolderId") == default_folder
                     and r.headers.get("location", "").endswith(r.get("id", "?")) and r.get("@odata.type") == "#microsoft.graph.contact")
    pat_id = pat.get("id")
    ctx.expect(megan.get(f"/me/contacts/{pat_id}?$select=displayName,emailAddresses"), 200, "GET the contact by id with $select",
               lambda r: r.get("emailAddresses", [{}])[0].get("address") == f"pat.{mk}@fabrikam.com" and "jobTitle" not in r.json)
    ctx.expect(megan.patch(f"/me/contacts/{pat_id}", {"jobTitle": "Head of Buying", "mobilePhone": "+1 425 555 0199"}), 200, "PATCH jobTitle/mobilePhone",
               lambda r: r.get("jobTitle") == "Head of Buying" and r.get("mobilePhone") == "+1 425 555 0199")
    ctx.expect(megan.patch(f"/me/contacts/{pat_id}", {"surname": f"Doe-Smith{mk}"}), 200,
               "renaming regenerates the display name (no displayName in the update)", lambda r: r.get("displayName") == f"Pat Doe-Smith{mk}")
    ctx.expect(megan.get(f"/me/contacts?$filter=emailAddresses/any(a:a/address eq 'pat.{mk}@fabrikam.com')&$select=displayName"), 200,
               "$filter emailAddresses/any(...) finds the contact by address", lambda r: [c.get("id") for c in r.value] == [pat_id])
    ctx.expect(megan.get("/me/contacts?$filter=companyName eq 'Fabrikam'&$orderby=displayName desc&$select=displayName"), 200,
               "$filter companyName + $orderby displayName desc", lambda r: [c.get("displayName") for c in r.value] == sorted(
                   [c.get("displayName") for c in r.value], reverse=True) and len(r.value) >= 2)
    ctx.expect(megan.get(f"/me/contacts?$filter=startswith(displayName,'Pat Doe')&$count=true&$select=id"), 200, "startswith + $count",
               lambda r: r.get("@odata.count") == 1)

    # ------------------------------------------------------------------ contacts delta (default folder)
    items, link = megan.delta("/me/contacts/delta?$select=displayName")
    ctx.check("contacts delta initial round has every default-folder contact", items is not None and link and {pat_id} <= {i.get("id") for i in items},
              [i.get("displayName") for i in items or []])
    quinn = megan.post("/me/contacts", {"givenName": "Quinn", "surname": f"Lee{mk}"})
    megan.delete(f"/me/contacts/{pat_id}")
    changes = megan.get(link)
    by_id = {i.get("id"): i for i in changes.value}
    ctx.expect(changes, 200, "delta round 2: the new contact, and the deleted one as @removed",
               lambda r: by_id.get(quinn.get("id"), {}).get("displayName") == f"Quinn Lee{mk}"
               and by_id.get(pat_id, {}).get("@removed", {}).get("reason") == "deleted")
    ctx.expect(megan.get(f"/me/contacts/{pat_id}"), 404, "the deleted contact -> 404")

    # ------------------------------------------------------------------ contact folders
    vendors = ctx.expect(megan.post("/me/contactFolders", {"displayName": f"Vendors {mk}"}), 201,
                         "create a contact folder under the default Contacts folder", lambda r: r.get("parentFolderId") == default_folder)
    ctx.expect(megan.post("/me/contactFolders", {"displayName": f"Vendors {mk}"}), 409, "a duplicate folder name -> 409 ErrorFolderExists",
               lambda r: r.error.get("code") == "ErrorFolderExists")
    folder_id = vendors.get("id")
    f_items, f_link = megan.delta(f"/me/contactFolders/{folder_id}/contacts/delta")
    ctx.check("folder contacts delta starts empty", f_items == [] and f_link, f_items)
    vera = ctx.expect(megan.post(f"/me/contactFolders/{folder_id}/contacts", {"givenName": "Vera", "surname": f"Vendor{mk}",
                                                                              "emailAddresses": [{"address": "vera@vendor.example"}]}), 201,
                      "create a contact in the folder", lambda r: r.get("parentFolderId") == folder_id)
    ctx.expect(megan.get(f"/me/contactFolders/{folder_id}/contacts"), 200, "the folder lists it", lambda r: [c.get("id") for c in r.value] == [vera.get("id")])
    ctx.expect(megan.get("/me/contacts?$top=100&$select=displayName"), 200, "GET /me/contacts (default folder) does not",
               lambda r: all(c.get("id") != vera.get("id") for c in r.value))
    ctx.expect(megan.get(f"/me/contacts/{vera.get('id')}?$select=parentFolderId"), 200, "...but /me/contacts/{id} still addresses it",
               lambda r: r.get("parentFolderId") == folder_id)
    sub = ctx.expect(megan.post(f"/me/contactFolders/{folder_id}/childFolders", {"displayName": "Drones"}), 201, "a child folder",
                     lambda r: r.get("parentFolderId") == folder_id)
    ctx.expect(megan.get("/me/contactFolders"), 200, "GET /me/contactFolders lists the top-level folder only",
               lambda r: folder_id in {f.get("id") for f in r.value} and sub.get("id") not in {f.get("id") for f in r.value})
    ctx.expect(megan.get(f"/me/contactFolders/{folder_id}/childFolders"), 200, "childFolders lists the child", lambda r: [f.get("id") for f in r.value] == [sub.get("id")])
    ctx.expect(megan.get(f_link), 200, "folder delta round 2 reports the new contact", lambda r: [c.get("id") for c in r.value] == [vera.get("id")])
    ctx.expect(megan.patch(f"/me/contactFolders/{folder_id}", {"displayName": f"Suppliers {mk}"}), 200, "rename the folder",
               lambda r: r.get("displayName") == f"Suppliers {mk}")

    # ------------------------------------------------------------------ People: relevance from contacts and mail
    people = megan.get("/me/people?$top=50")
    ctx.expect(people, 200, "GET /me/people: colleagues (OrganizationUser) with scored addresses, personal contacts too",
               lambda r: any(p.get("personType", {}).get("subclass") == "OrganizationUser" and p.get("scoredEmailAddresses") for p in r.value)
               and any(p.get("personType", {}).get("subclass") == "PersonalContact" for p in r.value))
    ctx.check("/me/people @odata.context names the people collection", "/people" in people.get("@odata.context", ""), people.get("@odata.context"))
    ctx.expect(megan.get(f'/me/people?$search="Vera"'), 200, "$search finds the contact just created in a folder",
               lambda r: [p.get("displayName") for p in r.value] == [f"Vera Vendor{mk}"])
    ctx.expect(megan.get('/me/people?$search="lynne@contoso"'), 200, "$search matches email addresses",
               lambda r: [p.get("displayName") for p in r.value] == ["Lynne Robbins"])
    before = score(people.value, "diego@contoso.com")
    for n in range(3):
        megan.post("/me/sendMail", {"message": {"subject": f"Benefits question {n} {mk}", "toRecipients": [{"emailAddress": {"address": "diego@contoso.com"}}]}})
    after_people = megan.get("/me/people?$top=50").value
    after = score(after_people, "diego@contoso.com")
    ctx.check("mailing Diego three times raises his relevance score by three", before is not None and after == before + 3, f"{before} -> {after}")
    colleagues = [p for p in after_people if p.get("personType", {}).get("subclass") == "OrganizationUser"]
    scores = [score([p], p.get("scoredEmailAddresses", [{}])[0].get("address")) for p in colleagues]
    ctx.check("...and colleagues stay ordered by relevance (scores non-increasing)", scores and scores == sorted(scores, reverse=True),
              [(p.get("displayName"), s) for p, s in zip(colleagues, scores)])
    ctx.expect(megan.delete(f"/me/contactFolders/{folder_id}"), 204, "delete the folder -> 204")
    ctx.expect(megan.get(f"/me/contacts/{vera.get('id')}"), 404, "its contacts are gone")
    ctx.expect(megan.get(f'/me/people?$search="Vera"'), 200, "and People no longer suggests them", lambda r: not r.value)

    # ------------------------------------------------------------------ permissions
    reader = narrow_client(ctx, admin, "megan", ["Contacts.Read"])
    ctx.check("fresh client: token carries exactly Contacts.Read", reader.claims.get("scp") == "Contacts.Read", reader.claims.get("scp"))
    ctx.expect(reader.get("/me/contacts?$select=displayName"), 200, "Contacts.Read lists contacts")
    ctx.expect(reader.post("/me/contacts", {"givenName": "No", "surname": "Write"}), 403, "Contacts.Read cannot create -> 403 ErrorAccessDenied",
               lambda r: r.error.get("code") == "ErrorAccessDenied")
    ctx.expect(reader.delete(f"/me/contacts/{quinn.get('id')}"), 403, "Contacts.Read cannot delete -> 403")
    ctx.expect(reader.get(f"/users/{adele_id}/contacts"), 403, "another user's contacts without Contacts.Read.Shared -> 403 ErrorAccessDenied",
               lambda r: r.error.get("code") == "ErrorAccessDenied")
    ctx.expect(reader.get("/me/people"), 403, "People needs People.Read -> 403")
    ctx.expect(ctx.app().get(f"/users/{adele_id}/contacts"), 403, "app-only without a Contacts role -> 403")
    ctx.expect(megan.delete(f"/me/contacts/{quinn.get('id')}"), 204, "clean up: delete the remaining contact -> 204")
