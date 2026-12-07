"""Outlook mail end to end: the folder tree as Thunderbird syncs it (delta + msgfolderroot), OData listing, sendMail
(JSON and MIME), drafts with attachments, reply/forward, move/copy, delta sync, inbox rules, Focused Inbox overrides,
automatic replies, mailbox settings and the permission model (delegated scopes, shared mailboxes, app-only)."""
import base64
import time
import uuid

from harness import Api, USERS

NAME = "mail"
TITLE = "Mail: folders, send/receive, drafts, attachments, rules, delta, settings, permissions"


def narrow_client(ctx, admin, user, scopes):
    """A delegated token carrying exactly `scopes`: a fresh public client (Entra v2 tokens carry every scope already
    consented for a client, so the shared sample client cannot produce a narrow token)."""
    app = admin.post("/applications", {"displayName": f"e2e mail {ctx.marker} {user} {' '.join(scopes)}", "isFallbackPublicClient": True,
                                       "publicClient": {"redirectUris": ["http://localhost"]}})
    token = ctx.token_request({"client_id": app.get("appId"), "grant_type": "password", "username": USERS[user][1], "password": ctx.password,
                               "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})
    return Api(ctx, token.get("access_token") or "")


def find(api, folder, subject, attempts=20, select="subject,from,isRead,parentFolderId,conversationId,hasAttachments,categories,inferenceClassification"):
    """Polls a folder for messages with an exact subject (delivery is synchronous, agents may lag a little)."""
    quoted = subject.replace("'", "''")
    for _ in range(attempts):
        r = api.get(f"/me/mailFolders/{folder}/messages?$filter=subject eq '{quoted}'&$select={select}")
        if r.status != 200 or r.value:
            return r.value
        time.sleep(0.5)
    return []


def run(ctx):
    mk = ctx.marker
    megan_id, adele_id = USERS["megan"][0], USERS["adele"][0]
    megan = ctx.user("megan", ["Mail.ReadWrite", "Mail.Send", "MailboxSettings.ReadWrite"])
    adele = ctx.user("adele", ["Mail.ReadWrite", "Mail.Send"])
    alex = ctx.user("alex", ["Mail.ReadWrite", "Mail.Send"])
    diego = ctx.user("diego", ["Mail.ReadWrite", "Mail.Send"])
    lynne = ctx.user("lynne", ["Mail.ReadWrite", "Mail.Send"])
    admin = ctx.user("megan", ["Application.ReadWrite.All"])

    # ------------------------------------------------------------------ folder tree the way Thunderbird syncs it
    first = megan.get("/me/mailFolders/delta()")
    delta_folders = first.value
    names = {f.get("displayName") for f in delta_folders}
    inbox_folder = next((f for f in delta_folders if f.get("displayName") == "Inbox"), {})
    root_id = inbox_folder.get("parentFolderId")
    ctx.expect(first, 200, "mailFolders/delta() (parameterless call syntax): the well-known folders and a deltaLink",
               lambda r: {"Inbox", "Drafts", "Sent Items", "Deleted Items", "Junk Email", "Archive"} <= names and r.get("@odata.deltaLink"))
    ctx.check("mailFolders delta never reports the mailbox root itself",
              root_id and all(f.get("id") != root_id and f.get("displayName") != "Top of Information Store" for f in delta_folders),
              [f.get("displayName") for f in delta_folders])
    root = megan.get("/me/mailFolders/msgfolderroot")
    top = megan.get("/me/mailFolders")
    top_ids = {f.get("id") for f in top.value}
    ctx.expect(root, 200, "GET mailFolders/msgfolderroot: 'Top of Information Store', the parent of the top-level folders",
               lambda r: r.get("displayName") == "Top of Information Store" and r.get("id") == root_id and r.get("isHidden") is False
               and r.get("totalItemCount") == 0 and r.get("unreadItemCount") == 0)
    ctx.check("msgfolderroot childFolderCount = number of top-level folders", root.get("childFolderCount") == len(top.value) > 0,
              f"{root.get('childFolderCount')} vs {len(top.value)}")
    ctx.expect(megan.get(f"/me/mailFolders/{root_id}?$select=displayName"), 200, "the root is also addressable by its id",
               lambda r: r.get("displayName") == "Top of Information Store")
    ctx.expect(top, 200, "GET /me/mailFolders lists only the folders directly under the root (not the root)",
               lambda r: r.value and all(f.get("parentFolderId") == root_id for f in r.value) and root_id not in top_ids)
    ctx.expect(megan.get("/me/mailFolders/msgfolderroot/childFolders"), 200, "msgfolderroot/childFolders = the top-level folders",
               lambda r: {f.get("id") for f in r.value} == top_ids)
    projects = ctx.expect(megan.post("/me/mailFolders/msgfolderroot/childFolders", {"displayName": f"Projects {mk}"}), 201,
                          "POST msgfolderroot/childFolders creates a top-level folder (Location header)",
                          lambda r: r.get("parentFolderId") == root_id and r.headers.get("location", "").endswith(r.get("id", "?")))
    projects_id = projects.get("id")
    ctx.check("the new folder is listed by GET /me/mailFolders", projects_id in {f.get("id") for f in megan.get("/me/mailFolders").value})
    child = ctx.expect(megan.post(f"/me/mailFolders/{projects_id}/childFolders", {"displayName": "Mark 9"}), 201,
                       "childFolders: nested folder under the new folder", lambda r: r.get("parentFolderId") == projects_id)
    ctx.check("nested folder is not listed at the top level", child.get("id") not in {f.get("id") for f in megan.get("/me/mailFolders").value})
    changes = megan.get(first.get("@odata.deltaLink"))
    ctx.expect(changes, 200, "folder delta round 2: exactly the two new folders, still without the root",
               lambda r: {f.get("id") for f in r.value} == {projects_id, child.get("id")})
    ctx.expect(megan.get(f"/me/mailFolders/{projects_id}?$select=childFolderCount"), 200, "childFolderCount counts the nested folder",
               lambda r: r.get("childFolderCount") == 1)
    ctx.expect(megan.delete("/me/mailFolders/inbox"), (400, 403), "a distinguished folder cannot be deleted (ErrorDeleteDistinguishedFolder)",
               lambda r: r.error.get("code") == "ErrorDeleteDistinguishedFolder")
    # A mailbox provisioned after startup gets the same tree, root included.
    directory = ctx.user("megan", ["User.ReadWrite.All"])
    hire = directory.post("/users", {"displayName": f"New Hire {mk}", "userPrincipalName": f"newhire{mk}@contoso.com", "mailNickname": f"newhire{mk}",
                                     "accountEnabled": True, "passwordProfile": {"password": f"Hire-{uuid.uuid4().hex[:10]}!", "forceChangePasswordNextSignIn": True}})
    hire_root = ctx.app().get(f"/users/{hire.get('id')}/mailFolders/msgfolderroot")
    hire_top = ctx.app().get(f"/users/{hire.get('id')}/mailFolders")
    ctx.check("a newly created user's mailbox has msgfolderroot above its top-level folders",
              hire.status == 201 and hire_root.status == 200 and hire_root.get("displayName") == "Top of Information Store"
              and hire_top.value and all(f.get("parentFolderId") == hire_root.get("id") for f in hire_top.value), f"{hire!r} {hire_root!r}")
    if hire.get("id"):
        directory.delete(f"/users/{hire.get('id')}")

    # ------------------------------------------------------------------ listing with OData query options
    page = megan.get("/me/messages?$select=subject,from&$top=2")
    ctx.expect(page, 200, "$select/$top: 2 projected messages, nextLink, context names the selection",
               lambda r: len(r.value) == 2 and r.get("@odata.nextLink") and "messages(subject,from)" in r.get("@odata.context", "")
               and all(set(m) <= {"id", "subject", "from", "@odata.etag"} for m in r.value))
    _, everything = megan.all("/me/messages?$select=id&$top=3")
    counted = megan.get("/me/messages?$count=true&$top=1&$select=id")
    ctx.check("following nextLink pages yields @odata.count messages, no duplicates",
              len(everything) == counted.get("@odata.count") == len({m["id"] for m in everything}), f"{len(everything)} vs {counted.get('@odata.count')}")
    raw_count = megan.get("/me/messages/$count")
    ctx.check("/me/messages/$count is a plain-text number", raw_count.status == 200 and raw_count.text.strip() == str(counted.get("@odata.count")), raw_count)
    ctx.expect(megan.get("/me/messages?$filter=importance eq 'high'&$select=subject,importance"), 200, "$filter importance eq 'high' finds Adele's budget question",
               lambda r: any(m.get("subject") == "Retail launch budget question" for m in r.value) and all(m.get("importance") == "high" for m in r.value))
    ordered = megan.get("/me/mailFolders/inbox/messages?$orderby=receivedDateTime desc&$select=receivedDateTime&$top=50").value
    ctx.check("$orderby receivedDateTime desc is ordered", [m["receivedDateTime"] for m in ordered] == sorted((m["receivedDateTime"] for m in ordered), reverse=True))
    seeded = megan.get("/me/mailFolders/inbox/messages?$filter=from/emailAddress/address eq 'lynne@contoso.com'&$select=subject,isRead,conversationId,body")
    ctx.expect(seeded, 200, "$filter on a nested property (from/emailAddress/address)", lambda r: any(m.get("subject") == "Mark 9 roadmap review" for m in r.value))
    roadmap = next((m for m in seeded.value if m.get("subject") == "Mark 9 roadmap review"), {})
    ctx.expect(megan.get("/me/mailFolders/inbox/messages?$search=\"roadmap\"&$select=subject"), 200, "$search finds the roadmap mail",
               lambda r: any("roadmap" in m.get("subject", "").lower() for m in r.value))

    # ------------------------------------------------------------------ sendMail (JSON): recipients, cc, bcc, Sent Items
    subject = f"Launch kit {mk}"
    ctx.expect(megan.post("/me/sendMail", {"message": {"subject": subject, "importance": "high", "body": {"contentType": "HTML", "content": "<p>Kit attached soon.</p>"},
                                                       "toRecipients": [{"emailAddress": {"address": "alex@contoso.com", "name": "Alex Wilber"}}],
                                                       "ccRecipients": [{"emailAddress": {"address": "diego@contoso.com"}}],
                                                       "bccRecipients": [{"emailAddress": {"address": "lynne@contoso.com"}}]}}), 202,
               "sendMail (JSON) -> 202 Accepted, no body", lambda r: not r.text)
    got = find(alex, "inbox", subject, select="subject,from,isRead,isDraft,importance,bccRecipients,body,ccRecipients")
    ctx.check("recipient (to): unread, not a draft, from Megan, importance and HTML body kept (contentType normalized)",
              len(got) == 1 and got[0].get("isRead") is False and got[0].get("isDraft") is False and got[0]["from"]["emailAddress"]["address"] == "megan@contoso.com"
              and got[0].get("importance") == "high" and got[0]["body"]["contentType"] == "html", got)
    ctx.check("recipient copy does not reveal Bcc", got and not got[0].get("bccRecipients"), got)
    ctx.check("cc recipient got it too", len(find(diego, "inbox", subject)) == 1)
    ctx.check("bcc recipient got it too", len(find(lynne, "inbox", subject)) == 1)
    sent = find(megan, "sentitems", subject, select="subject,isRead,isDraft,sentDateTime,bccRecipients")
    ctx.check("sender keeps a copy in Sent Items (with its Bcc)", len(sent) == 1 and sent[0].get("isDraft") is False and sent[0].get("sentDateTime")
              and sent[0].get("bccRecipients"), sent)
    quiet = f"No copy {mk}"
    ctx.expect(megan.post("/me/sendMail", {"message": {"subject": quiet, "toRecipients": [{"emailAddress": {"address": "alex@contoso.com"}}]},
                                           "saveToSentItems": False}), 202, "sendMail with saveToSentItems=false")
    ctx.check("saveToSentItems=false: delivered, but nothing in Sent Items", len(find(alex, "inbox", quiet)) == 1 and not find(megan, "sentitems", quiet, attempts=1))
    ctx.expect(megan.post("/me/sendMail", {"message": {"subject": "nobody"}}), 400, "sendMail without recipients -> 400 ErrorInvalidRecipients",
               lambda r: r.error.get("code") == "ErrorInvalidRecipients")

    # ------------------------------------------------------------------ MIME: sendMail and draft upload (base64 RFC 5322, text/plain)
    mime_subject = f"MIME status {mk}"
    message_id = f"<mime-{uuid.uuid4().hex[:12]}@contoso.com>"
    mime = (f"From: Megan Bowen <megan@contoso.com>\r\nTo: Alex Wilber <alex@contoso.com>\r\nSubject: {mime_subject}\r\nMessage-ID: {message_id}\r\n"
            "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nStatus: the Mark 9 launch kit ships Friday.\r\n")
    ctx.expect(megan.post("/me/sendMail", raw=base64.b64encode(mime.encode()), content_type="text/plain"), 202, "sendMail with a base64 MIME body (text/plain) -> 202")
    mime_got = find(alex, "inbox", mime_subject, select="subject,internetMessageId,body,from")
    ctx.check("MIME mail delivered with its Message-ID and text body", len(mime_got) == 1 and mime_got[0].get("internetMessageId") == message_id
              and "Mark 9 launch kit" in mime_got[0].get("body", {}).get("content", ""), mime_got)
    if mime_got:
        raw = alex.get(f"/me/messages/{mime_got[0]['id']}/$value")
        ctx.check("GET message/$value returns the RFC 5322 source", raw.status == 200 and f"Subject: {mime_subject}" in raw.text and message_id in raw.text, raw)
    upload = megan.post("/me/messages", raw=base64.b64encode(mime.replace(mime_subject, f"MIME draft {mk}").encode()), content_type="text/plain")
    ctx.expect(upload, 201, "POST /me/messages with MIME creates a draft", lambda r: r.get("subject") == f"MIME draft {mk}" and r.get("isDraft") is True)

    # ------------------------------------------------------------------ draft lifecycle with an attachment, delivered to Adele (her agent answers)
    drafts_id = megan.get("/me/mailFolders/drafts?$select=id").get("id")
    draft_subject = f"Store list {mk}"
    draft = ctx.expect(megan.post("/me/messages", {"subject": "Store list", "body": {"contentType": "HTML", "content": "<p>Draft</p>"},
                                                   "toRecipients": [{"emailAddress": {"address": "adele@contoso.com"}}]}), 201,
                       "POST /me/messages -> 201 draft in Drafts, Location header",
                       lambda r: r.get("isDraft") is True and r.get("parentFolderId") == drafts_id and r.headers.get("location", "").endswith(r.get("id", "?")))
    draft_id = draft.get("id")
    ctx.expect(megan.patch(f"/me/messages/{draft_id}", {"subject": draft_subject, "body": {"contentType": "HTML", "content": "<p>Seattle and Redmond added.</p>"}}), 200,
               "PATCH the draft (subject, body)", lambda r: r.get("subject") == draft_subject)
    content = b"Seattle\nRedmond\nPortland\n"
    att = ctx.expect(megan.post(f"/me/messages/{draft_id}/attachments", {"@odata.type": "#microsoft.graph.fileAttachment", "name": "stores.txt",
                                                                         "contentType": "text/plain", "contentBytes": base64.b64encode(content).decode()}), 201,
                     "add a fileAttachment -> 201", lambda r: r.get("@odata.type") == "#microsoft.graph.fileAttachment" and r.get("name") == "stores.txt")
    ctx.expect(megan.get(f"/me/messages/{draft_id}/attachments"), 200, "list attachments: typed (@odata.type) fileAttachment",
               lambda r: [a.get("@odata.type") for a in r.value] == ["#microsoft.graph.fileAttachment"])
    value = megan.get(f"/me/messages/{draft_id}/attachments/{att.get('id')}/$value")
    ctx.check("attachment/$value returns the raw file with its content type", value.status == 200 and value.body == content
              and value.headers.get("content-type", "").startswith("text/plain"), value)
    ctx.expect(megan.get(f"/me/messages/{draft_id}?$select=hasAttachments"), 200, "hasAttachments is true", lambda r: r.get("hasAttachments") is True)
    ctx.expect(megan.get(f"/me/messages/{draft_id}?$expand=attachments&$select=subject"), 200, "$expand=attachments", lambda r: len(r.get("attachments") or []) == 1)
    ctx.expect(megan.post(f"/me/messages/{draft_id}/send"), 202, "send the draft -> 202")
    ctx.expect(megan.get(f"/me/messages/{draft_id}"), 404, "the sent draft has left Drafts (old id 404)")
    delivered = find(adele, "inbox", draft_subject)
    ctx.check("Adele received it with the attachment", len(delivered) == 1 and delivered[0].get("hasAttachments") is True, delivered)
    if delivered:
        files = adele.get(f"/me/messages/{delivered[0]['id']}/attachments").value
        ctx.check("the delivered attachment has the same bytes", [base64.b64decode(a.get("contentBytes", "")) for a in files] == [content], files)
    auto = find(megan, "inbox", f"RE: {draft_subject}", attempts=30)
    ctx.check("Adele's mail agent replied in the same conversation (RE: ... in Megan's inbox)",
              len(auto) == 1 and auto[0]["from"]["emailAddress"]["address"] == "adele@contoso.com"
              and delivered and auto[0].get("conversationId") == delivered[0].get("conversationId"), auto)
    ctx.check("sent draft is in Sent Items", len(find(megan, "sentitems", draft_subject)) == 1)

    # ------------------------------------------------------------------ reply / replyAll / forward and their draft variants
    ctx.expect(megan.post(f"/me/messages/{roadmap.get('id')}/reply", {"comment": f"Launch kit by Feb 1 ({mk})"}), 202, "reply -> 202")
    replies = find(lynne, "inbox", "RE: Mark 9 roadmap review", select="subject,conversationId,body")
    ctx.check("Lynne got the reply in the original conversation, with the comment",
              any(r.get("conversationId") == roadmap.get("conversationId") and mk in r.get("body", {}).get("content", "") for r in replies), replies)
    budget = megan.get("/me/mailFolders/inbox/messages?$filter=subject eq 'Retail launch budget question'&$select=id").value
    ctx.expect(megan.post(f"/me/messages/{budget[0]['id'] if budget else 'x'}/replyAll", {"comment": f"Approved ({mk})"}), 202, "replyAll -> 202")
    ctx.check("replyAll reaches the sender (Adele) and the cc (Alex)", find(adele, "inbox", "RE: Retail launch budget question")
              and find(alex, "inbox", "RE: Retail launch budget question"))
    ctx.expect(megan.post(f"/me/messages/{roadmap.get('id')}/forward", {"comment": "FYI",
                                                                        "toRecipients": [{"emailAddress": {"address": "diego@contoso.com"}}]}), 202, "forward -> 202")
    ctx.check("Diego got the forward", len(find(diego, "inbox", "FW: Mark 9 roadmap review")) >= 1)
    ctx.expect(megan.post(f"/me/messages/{roadmap.get('id')}/forward", {"comment": "nobody"}), 400, "forward without recipients -> 400")
    cr = ctx.expect(megan.post(f"/me/messages/{roadmap.get('id')}/createReply", {"comment": "Draft answer"}), 201,
                    "createReply -> 201 draft addressed to the sender",
                    lambda r: r.get("isDraft") is True and r.get("subject") == "RE: Mark 9 roadmap review"
                    and [x["emailAddress"]["address"] for x in r.get("toRecipients", [])] == ["lynne@contoso.com"])
    ctx.expect(megan.get(f"/me/mailFolders/drafts/messages/{cr.get('id')}?$select=subject"), 200, "the reply draft sits in Drafts")
    cf = ctx.expect(megan.post(f"/me/messages/{roadmap.get('id')}/createForward", {"toRecipients": [{"emailAddress": {"address": "alex@contoso.com"}}]}), 201,
                    "createForward -> 201 FW: draft with the given recipients",
                    lambda r: r.get("subject") == "FW: Mark 9 roadmap review" and r.get("toRecipients", [{}])[0].get("emailAddress", {}).get("address") == "alex@contoso.com")
    ctx.expect(megan.post(f"/me/messages/{cf.get('id')}/send"), 202, "send the forward draft")
    ctx.check("Alex got the forwarded draft", len(find(alex, "inbox", "FW: Mark 9 roadmap review")) >= 1)
    ctx.expect(megan.delete(f"/me/messages/{cr.get('id')}"), 204, "discard the reply draft -> 204")

    # ------------------------------------------------------------------ flags, categories, read state and folder counters
    before = megan.get("/me/mailFolders/inbox?$select=unreadItemCount").get("unreadItemCount")
    ctx.expect(megan.patch(f"/me/messages/{roadmap.get('id')}", {"isRead": True, "flag": {"flagStatus": "flagged"}, "categories": ["Red category"]}), 200,
               "PATCH isRead/flag/categories on a received message", lambda r: r.get("isRead") is True and r.get("flag", {}).get("flagStatus") == "flagged")
    ctx.expect(megan.get("/me/mailFolders/inbox?$select=unreadItemCount"), 200, "inbox unreadItemCount drops by one", lambda r: r.get("unreadItemCount") == before - 1)
    ctx.expect(megan.get("/me/messages?$filter=flag/flagStatus eq 'flagged'&$select=subject"), 200, "$filter on flag/flagStatus",
               lambda r: any(m.get("id") == roadmap.get("id") for m in r.value))
    ctx.expect(megan.patch(f"/me/messages/{roadmap.get('id')}", {"subject": "rewritten"}), 400,
               "subject of a received message is read-only -> 400 ErrorInvalidPropertyUpdateSentMessage",
               lambda r: r.error.get("code") == "ErrorInvalidPropertyUpdateSentMessage")

    # ------------------------------------------------------------------ delta on the inbox, then move/copy (ids change on move)
    inbox_items, inbox_link = megan.delta("/me/mailFolders/inbox/messages/delta?$select=subject,isRead")
    ctx.check("inbox delta initial round lists the inbox", inbox_items is not None and any(i.get("id") == roadmap.get("id") for i in inbox_items) and inbox_link)
    paged = megan.get("/me/mailFolders/inbox/messages/delta?$select=subject", headers={"Prefer": "odata.maxpagesize=2"})
    ctx.expect(paged, 200, "delta honours Prefer: odata.maxpagesize (Preference-Applied, nextLink)",
               lambda r: len(r.value) == 2 and r.get("@odata.nextLink") and "odata.maxpagesize=2" in r.headers.get("preference-applied", ""))
    fresh = f"Delta ping {mk}"
    lynne.post("/me/sendMail", {"message": {"subject": fresh, "toRecipients": [{"emailAddress": {"address": "megan@contoso.com"}}]}})
    moved = ctx.expect(megan.post(f"/me/messages/{roadmap.get('id')}/move", {"destinationId": projects_id}), 201,
                       "move to a folder -> 201 with the moved message (new id)", lambda r: r.get("parentFolderId") == projects_id and r.get("id") != roadmap.get("id"))
    ctx.expect(megan.get(f"/me/messages/{roadmap.get('id')}"), 404, "the pre-move id no longer resolves")
    round2 = megan.get(inbox_link)
    by_id = {i.get("id"): i for i in round2.value}
    ctx.expect(round2, 200, "inbox delta round 2: the new mail, and the moved-out message as @removed",
               lambda r: any(i.get("subject") == fresh for i in r.value) and by_id.get(roadmap.get("id"), {}).get("@removed", {}).get("reason") == "deleted"
               and r.get("@odata.deltaLink"))
    ctx.expect(megan.get(f"/me/mailFolders/{projects_id}/messages?$select=subject,flag"), 200, "the destination folder lists it, flag kept",
               lambda r: [m.get("id") for m in r.value] == [moved.get("id")] and r.value[0].get("flag", {}).get("flagStatus") == "flagged")
    copied = ctx.expect(megan.post(f"/me/messages/{moved.get('id')}/copy", {"destinationId": "archive"}), 201, "copy to Archive -> 201, a new item",
                        lambda r: r.get("id") not in (moved.get("id"), None) and r.get("subject") == "Mark 9 roadmap review")
    ctx.expect(megan.get(f"/me/messages/{moved.get('id')}?$select=parentFolderId"), 200, "the copy source stays where it was",
               lambda r: r.get("parentFolderId") == projects_id)
    ctx.expect(megan.post(f"/me/messages/{copied.get('id')}/move", {"destinationId": "not-a-folder"}), (400, 404), "move to an unknown folder -> 4xx")

    # ------------------------------------------------------------------ folder rename, move and delete
    ctx.expect(megan.patch(f"/me/mailFolders/{projects_id}", {"displayName": f"Projects 2027 {mk}"}), 200, "rename a folder",
               lambda r: r.get("displayName") == f"Projects 2027 {mk}")
    ctx.expect(megan.post(f"/me/mailFolders/{child.get('id')}/move", {"destinationId": "archive"}), 201, "move a folder under Archive",
               lambda r: r.get("parentFolderId") == megan.get("/me/mailFolders/archive?$select=id").get("id"))
    ctx.expect(megan.delete(f"/me/mailFolders/{projects_id}"), 204, "delete the folder -> 204")
    ctx.expect(megan.get(f"/me/mailFolders/{projects_id}"), 404, "deleted folder -> 404")
    ctx.expect(megan.get(f"/me/messages/{moved.get('id')}"), 404, "its messages went with it")

    # ------------------------------------------------------------------ inbox rules: CRUD and their effect on delivery
    rules_folder = megan.post("/me/mailFolders", {"displayName": f"Lynne {mk}"}).get("id")
    rule = ctx.expect(megan.post("/me/mailFolders/inbox/messageRules", {
        "displayName": f"Lynne roadmap {mk}", "sequence": 2, "isEnabled": True,
        "conditions": {"senderContains": ["lynne"], "subjectContains": [mk]},
        "actions": {"moveToFolder": rules_folder, "markAsRead": True, "assignCategories": ["Roadmap"], "stopProcessingRules": True}}), 201,
        "create an inbox rule -> 201", lambda r: r.get("isEnabled") is True and r.get("hasError") is False)
    ctx.expect(megan.get("/me/mailFolders/inbox/messageRules"), 200, "list rules", lambda r: any(x.get("id") == rule.get("id") for x in r.value))
    ruled = f"Roadmap v2 {mk}"
    lynne.post("/me/sendMail", {"message": {"subject": ruled, "toRecipients": [{"emailAddress": {"address": "megan@contoso.com"}}]}})
    landed = find(megan, rules_folder, ruled)
    ctx.check("the rule moved Lynne's mail into its folder, marked it read and categorized it",
              len(landed) == 1 and landed[0].get("isRead") is True and landed[0].get("categories") == ["Roadmap"], landed)
    ctx.check("...and it is not in the inbox", not find(megan, "inbox", ruled, attempts=1))
    ctx.expect(megan.patch(f"/me/mailFolders/inbox/messageRules/{rule.get('id')}", {"isEnabled": False}), 200, "disable the rule",
               lambda r: r.get("isEnabled") is False)
    unruled = f"Roadmap v3 {mk}"
    lynne.post("/me/sendMail", {"message": {"subject": unruled, "toRecipients": [{"emailAddress": {"address": "megan@contoso.com"}}]}})
    ctx.check("a disabled rule no longer applies (mail stays in the inbox, unread)", [m.get("isRead") for m in find(megan, "inbox", unruled)] == [False])
    ctx.expect(megan.delete(f"/me/mailFolders/inbox/messageRules/{rule.get('id')}"), 204, "delete the rule -> 204")

    # ------------------------------------------------------------------ Focused Inbox overrides
    ctx.expect(megan.get("/me/inferenceClassification"), 200, "inferenceClassification singleton exists")
    override = ctx.expect(megan.post("/me/inferenceClassification/overrides", {"classifyAs": "other",
                                                                              "senderEmailAddress": {"name": "Diego Siciliani", "address": "diego@contoso.com"}}),
                          201, "create a Focused Inbox override (Diego -> Other)", lambda r: r.get("classifyAs") == "other")
    ctx.expect(megan.post("/me/inferenceClassification/overrides", {"classifyAs": "focused", "senderEmailAddress": {"address": "diego@contoso.com"}}),
               (400, 409), "a second override for the same sender is rejected")
    other = f"Benefits FAQ {mk}"
    diego.post("/me/sendMail", {"message": {"subject": other, "toRecipients": [{"emailAddress": {"address": "megan@contoso.com"}}]}})
    ctx.check("Diego's new mail is classified Other", [m.get("inferenceClassification") for m in find(megan, "inbox", other)] == ["other"])
    ctx.expect(megan.get("/me/mailFolders/inbox/messages?$filter=inferenceClassification eq 'focused'&$select=subject&$top=100"), 200,
               "the Focused view ($filter inferenceClassification eq 'focused') leaves it out", lambda r: all(m.get("subject") != other for m in r.value))
    ctx.expect(megan.delete(f"/me/inferenceClassification/overrides/{override.get('id')}"), 204, "delete the override -> 204")

    # ------------------------------------------------------------------ mailbox settings and automatic replies (out of office)
    settings = ctx.expect(megan.get("/me/mailboxSettings"), 200, "GET mailboxSettings (timeZone, language, automaticRepliesSetting)",
                          lambda r: r.get("timeZone") and r.get("language", {}).get("locale") and r.get("automaticRepliesSetting", {}).get("status"))
    ctx.expect(megan.get("/me/mailboxSettings/timeZone"), 200, "GET mailboxSettings/timeZone -> { value }", lambda r: r.get("value") == settings.get("timeZone"))
    ctx.expect(megan.patch("/me/mailboxSettings", {"automaticRepliesSetting": {"status": "alwaysEnabled", "internalReplyMessage": f"<p>Out until Monday {mk}</p>",
                                                                               "externalReplyMessage": "Out of office"}}), 200,
               "PATCH automaticRepliesSetting -> alwaysEnabled", lambda r: r.get("automaticRepliesSetting", {}).get("status") == "alwaysEnabled")
    ctx.expect(megan.get("/me/mailboxSettings/automaticRepliesSetting"), 200, "GET mailboxSettings/automaticRepliesSetting reflects it",
               lambda r: r.get("status") == "alwaysEnabled")
    oof = f"Quick question {mk}"
    diego.post("/me/sendMail", {"message": {"subject": oof, "toRecipients": [{"emailAddress": {"address": "megan@contoso.com"}}]}})
    reply = find(diego, "inbox", f"Automatic reply: {oof}", select="subject,from,body")
    ctx.check("the sender gets Megan's automatic reply with the internal message", len(reply) == 1 and mk in reply[0].get("body", {}).get("content", "")
              and reply[0]["from"]["emailAddress"]["address"] == "megan@contoso.com", reply)
    ctx.expect(megan.patch("/me/mailboxSettings", {"automaticRepliesSetting": {"status": "disabled"}}), 200, "turn automatic replies off")
    silent = f"Follow-up {mk}"
    diego.post("/me/sendMail", {"message": {"subject": silent, "toRecipients": [{"emailAddress": {"address": "megan@contoso.com"}}]}})
    ctx.check("no automatic reply once disabled", not find(diego, "inbox", f"Automatic reply: {silent}", attempts=2))

    # ------------------------------------------------------------------ permissions: delegated scopes, other mailboxes, app-only
    reader = narrow_client(ctx, admin, "megan", ["Mail.Read"])
    ctx.check("fresh client: token carries exactly Mail.Read", reader.claims.get("scp") == "Mail.Read", reader.claims.get("scp"))
    ctx.expect(reader.get("/me/mailFolders/inbox/messages?$top=1&$select=subject"), 200, "Mail.Read reads the inbox")
    ctx.expect(reader.post("/me/sendMail", {"message": {"subject": "x", "toRecipients": [{"emailAddress": {"address": "alex@contoso.com"}}]}}), 403,
               "Mail.Read cannot send -> 403 ErrorAccessDenied", lambda r: r.error.get("code") == "ErrorAccessDenied")
    ctx.expect(reader.patch(f"/me/messages/{copied.get('id')}", {"isRead": False}), 403, "Mail.Read cannot update a message -> 403 ErrorAccessDenied",
               lambda r: r.error.get("code") == "ErrorAccessDenied")
    ctx.expect(reader.get(f"/users/{adele_id}/messages?$top=1"), 403, "another user's mailbox without Mail.Read.Shared -> 403 ErrorAccessDenied",
               lambda r: r.error.get("code") == "ErrorAccessDenied")
    ctx.expect(reader.get("/me/mailboxSettings"), 403, "mailboxSettings without MailboxSettings.Read -> 403 ErrorAccessDenied",
               lambda r: r.error.get("code") == "ErrorAccessDenied")
    ctx.expect(alex.get(f"/users/{megan_id}/mailFolders/inbox/messages?$top=1"), 403, "Alex (Mail.ReadWrite, no .Shared) cannot open Megan's inbox")
    ctx.expect(alex.post(f"/users/{megan_id}/sendMail", {"message": {"subject": "spoof", "toRecipients": [{"emailAddress": {"address": "diego@contoso.com"}}]}}),
               403, "Alex cannot send as Megan without Mail.Send.Shared")
    basic = narrow_client(ctx, admin, "megan", ["Mail.ReadBasic"])
    listed = basic.get("/me/mailFolders/inbox/messages?$top=5")
    ctx.expect(listed, 200, "Mail.ReadBasic lists messages (subject, sender, dates)", lambda r: r.value and all(m.get("subject") is not None for m in r.value))
    ctx.check("Mail.ReadBasic responses omit body and bodyPreview", listed.value and all("body" not in m and "bodyPreview" not in m for m in listed.value),
              [sorted(m)[:12] for m in listed.value[:1]])
    ctx.expect(basic.get(f"/me/messages/{copied.get('id')}/attachments"), 403, "Mail.ReadBasic cannot read attachments -> 403")
    ctx.expect(basic.get(f"/me/messages/{copied.get('id')}/$value"), 403, "Mail.ReadBasic cannot download MIME -> 403")
    folders_only = narrow_client(ctx, admin, "megan", ["User.Read"])
    ctx.expect(folders_only.get("/me/mailFolders"), 403, "User.Read alone cannot list mail folders -> 403")
    app = ctx.app()
    ctx.expect(app.get(f"/users/{adele_id}/mailFolders/inbox/messages?$select=subject&$top=50"), 200, "app-only (Mail.Read role) reads Adele's inbox",
               lambda r: any(m.get("subject") == draft_subject for m in r.value))
    ctx.expect(app.post(f"/users/{adele_id}/messages/{delivered[0]['id'] if delivered else 'x'}/move", {"destinationId": "archive"}), 403,
               "app-only without Mail.ReadWrite cannot move mail -> 403")
    ctx.expect(app.get("/me/messages"), (400, 403), "/me with an app-only token is rejected")
