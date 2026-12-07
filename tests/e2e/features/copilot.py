"""Microsoft 365 Copilot APIs on Microsoft Graph end to end: the Retrieval API (SharePoint, OneDrive and connector
grounding with extracts + relevance scores, KQL filterExpression incl. the documented "invalid KQL is ignored",
resourceMetadata, permission and ACL trimming that follows OneDrive sharing), the Chat API (conversations, multi-turn
chat with attributions, additional context, contextual files, streaming), the AI interaction export (application
permission granted through an app role assignment), meeting AI insights, and the admin package catalog."""
import json
import uuid

from harness import GRAPH_BETA, PUBLIC_CLIENT, TENANT, USERS, Api

NAME = "copilot"
TITLE = "Copilot: retrieval (SP/ODB/connectors, KQL, trimming), chat conversations, interaction export, meeting insights, catalog"

CHAT_SCOPES = ["Sites.Read.All", "Mail.Read", "People.Read.All", "OnlineMeetingTranscript.Read.All", "Chat.Read",
               "ChannelMessage.Read.All", "ExternalItem.Read.All"]
GRAPH_SP = "f2c1b0a3-0000-4000-8000-00000000000a"  # Microsoft Graph service principal (seed)
RETRO_MEETING = "MSo2ZTdiNzY4ZS1tZWV0aW5n"          # Megan's seeded "Q3 marketing retrospective" (with transcript)


def fresh_client(ctx, admin, label):
    """A newly registered public client: nothing is consented yet, so its tokens carry exactly the requested scopes."""
    created = admin.post("/applications", {"displayName": f"e2e copilot {label} {ctx.marker}", "isFallbackPublicClient": True,
                                           "publicClient": {"redirectUris": ["http://localhost"]}})
    if created.status != 201:
        raise RuntimeError(f"cannot register a test client: {created!r}")
    return created.get("appId")


def retrieve(api, query, source, **extra):
    body = {"queryString": query, "dataSource": source}
    body.update(extra)
    return api.post("/copilot/retrieval", body)


def urls(response):
    return [h.get("webUrl") for h in response.get("retrievalHits", [])]


def extract_texts(response):
    return [e.get("text", "") for h in response.get("retrievalHits", []) for e in h.get("extracts", [])]


def run(ctx):
    m = ctx.marker
    megan_id, adele_id = USERS["megan"][0], USERS["adele"][0]
    admin = ctx.user("megan", ["Application.ReadWrite.All", "AppRoleAssignment.ReadWrite.All"])
    megan = ctx.user("megan", ["Files.Read.All", "Sites.Read.All", "ExternalItem.Read.All"])

    # ================================================================== Retrieval API
    handbook = retrieve(megan, "How many vacation days do employees get per year?", "sharePoint")
    hits = handbook.get("retrievalHits", [])
    ctx.expect(handbook, 200, "retrieval (sharePoint): the Employee Handbook is the top hit",
               lambda r: hits and hits[0].get("webUrl", "").endswith("/sites/hr/Shared%20Documents/Employee%20Handbook.docx"))
    scores = [e.get("relevanceScore") for e in (hits[0].get("extracts", []) if hits else [])]
    ctx.check("extracts carry the grounding text with relevanceScores in (0, 1], best first",
              any("25 days of paid vacation" in t for t in extract_texts(handbook))
              and scores and all(0 < s <= 1 for s in scores) and scores == sorted(scores, reverse=True), hits[:1])
    ctx.check("SharePoint hits are listItem resources with no metadata unless requested",
              all(h.get("resourceType") == "listItem" and h.get("resourceMetadata") == {} for h in hits), hits)
    with_meta = retrieve(megan, "How many vacation days do employees get per year?", "sharePoint", resourceMetadata=["title", "author"])
    ctx.expect(with_meta, 200, "resourceMetadata [title, author] returns exactly those fields",
               lambda r: r.get("retrievalHits") and set(r.get("retrievalHits")[0].get("resourceMetadata", {})) == {"title", "author"}
               and r.get("retrievalHits")[0].get("resourceMetadata", {}).get("title") == "Employee Handbook.docx")
    ctx.expect(megan.post(f"{GRAPH_BETA}/copilot/retrieval", {"queryString": "travel booking rules", "dataSource": "sharePoint"}), 200,
               "the beta endpoint serves the same API", lambda r: any("Travel%20Policy.docx" in u for u in urls(r)))

    onedrive = retrieve(megan, "What is the total Q4 marketing budget?", "oneDriveBusiness")
    ctx.expect(onedrive, 200, "retrieval (oneDriveBusiness) grounds on Megan's own Q4 Budget.docx and not SharePoint sites",
               lambda r: urls(r) and urls(r)[0].endswith("/Projects/Q4%20Budget.docx")
               and all(u.startswith("https://contoso-my.sharepoint.com/") for u in urls(r))
               and any("$250,000" in t for t in extract_texts(r)))

    # filterExpression (KQL) scopes before ranking; invalid KQL runs as if there were no filter (documented).
    unfiltered = retrieve(megan, "policy for travel and vacation", "sharePoint")
    scoped = retrieve(megan, "policy for travel and vacation", "sharePoint", filterExpression='Filename:"Travel Policy.docx"')
    ctx.expect(scoped, 200, "filterExpression Filename:\"Travel Policy.docx\" scopes to that file",
               lambda r: len(urls(r)) == 1 and urls(r)[0].endswith("Travel%20Policy.docx"))
    ctx.check("without the filter both HR documents are retrieved", len(urls(unfiltered)) >= 2, urls(unfiltered))
    ctx.expect(retrieve(megan, "policy for travel and vacation", "sharePoint", filterExpression='NOT Filename:"Travel Policy.docx"'), 200,
               "NOT in filterExpression excludes the file", lambda r: urls(r) and not any("Travel%20Policy" in u for u in urls(r)))
    ctx.expect(retrieve(megan, "policy for travel and vacation", "sharePoint", filterExpression='Path:"https://contoso.sharepoint.com/sites/hr/" AND FileExtension:docx'),
               200, "Path + FileExtension restrictions combine with AND", lambda r: sorted(urls(r)) == sorted(urls(unfiltered)))
    ctx.expect(retrieve(megan, "policy for travel and vacation", "sharePoint", filterExpression='Filename:"Travel Policy.docx'), 200,
               "malformed KQL (unbalanced quote) is ignored: same hits as no filter", lambda r: urls(r) == urls(unfiltered))
    ctx.expect(retrieve(megan, "policy for travel and vacation", "sharePoint", maximumNumberOfResults=1), 200,
               "maximumNumberOfResults=1 caps the hits", lambda r: len(urls(r)) == 1)

    ctx.expect(retrieve(megan, "anything", "sharePoint", maximumNumberOfResults=26), 400, "maximumNumberOfResults above 25 -> 400")
    ctx.expect(retrieve(megan, "anything", "mailbox"), 400, "unknown dataSource -> 400")
    ctx.expect(megan.post("/copilot/retrieval", {"dataSource": "sharePoint"}), 400, "missing queryString -> 400")
    ctx.expect(retrieve(megan, "x" * 1501, "sharePoint"), 400, "queryString over 1,500 characters -> 400")

    # Connectors: ACLs trim per user; dataSourceConfiguration scopes the connections.
    kb_config = {"dataSourceConfiguration": {"externalItem": {"connections": [{"connectionId": "contosokb"}]}}}
    megan_kb = retrieve(megan, "How do I reset the Mark 9 drone?", "externalItem", **kb_config)
    ctx.expect(megan_kb, 200, "retrieval (externalItem) returns connector extracts as externalItem resources",
               lambda r: r.get("retrievalHits") and all(h.get("resourceType") == "externalItem" for h in r.get("retrievalHits"))
               and any("reset" in t.lower() for t in extract_texts(r)))
    lynne = ctx.user("lynne", ["Files.Read.All", "Sites.Read.All", "ExternalItem.Read.All"])
    lynne_kb = retrieve(lynne, "Mark 9 drone", "externalItem", **kb_config)
    ctx.check("connector ACL trimming: Lynne retrieves more connector items than Megan (kb-1002 is Lynne-only)",
              lynne_kb.status == 200 and len(urls(lynne_kb)) > len(urls(retrieve(megan, "Mark 9 drone", "externalItem", **kb_config))),
              (urls(lynne_kb), urls(megan_kb)))

    # Permissions: both Files.Read.All and Sites.Read.All for SharePoint/OneDrive; ExternalItem.Read.All for connectors;
    # application permissions are not supported.
    files_only = ctx.user("diego", ["Files.Read.All"], client=fresh_client(ctx, admin, "files-only"))
    ctx.expect(retrieve(files_only, "vacation days", "sharePoint"), 403, "Files.Read.All without Sites.Read.All -> 403",
               lambda r: "Sites.Read.All" in r.error.get("message", ""))
    no_connectors = ctx.user("diego", ["Files.Read.All", "Sites.Read.All"], client=fresh_client(ctx, admin, "no-connectors"))
    ctx.expect(retrieve(no_connectors, "Mark 9 drone", "externalItem"), 403, "externalItem without ExternalItem.Read.All -> 403",
               lambda r: "ExternalItem.Read.All" in r.error.get("message", ""))
    ctx.expect(retrieve(ctx.app(), "vacation days", "sharePoint"), 403, "application permissions are not supported (403)")

    # Cross-feature: OneDrive sharing changes what Copilot can ground on.
    writer = ctx.user("megan", ["Files.ReadWrite.All", "Sites.ReadWrite.All"])
    note = writer.put(f"/me/drive/root:/Projects/Launch brief {m}.txt:/content",
                      raw=f"Launch brief {m}: the Falcon retail launch opens in 14 stores on March 3.".encode(), content_type="text/plain")
    ctx.expect(note, 201, "Megan uploads a new launch brief to OneDrive")
    ctx.expect(retrieve(megan, f"When does the Falcon retail launch open {m}?", "oneDriveBusiness"), 200,
               "retrieval grounds on the fresh upload immediately", lambda r: any("March 3" in t for t in extract_texts(r)))
    adele = ctx.user("adele", ["Files.Read.All", "Sites.Read.All"])
    ctx.expect(retrieve(adele, f"When does the Falcon retail launch open {m}?", "oneDriveBusiness"), 200,
               "Adele's retrieval cannot see Megan's unshared brief", lambda r: not any("March 3" in t for t in extract_texts(r)))
    writer.post(f"/me/drive/items/{note.get('id')}/invite", {"recipients": [{"email": "adele@contoso.com"}], "roles": ["read"],
                                                            "requireSignIn": True, "sendInvitation": False})
    ctx.expect(retrieve(adele, f"When does the Falcon retail launch open {m}?", "oneDriveBusiness"), 200,
               "after Megan shares it, Adele's retrieval grounds on it", lambda r: any("March 3" in t for t in extract_texts(r)))

    # ================================================================== Chat API (beta)
    chat = ctx.user("megan", CHAT_SCOPES + ["Files.Read.All"], base=GRAPH_BETA)
    conversation = chat.post("/copilot/conversations", {})
    ctx.expect(conversation, 201, "POST /copilot/conversations -> 201 {id, displayName '', status active, turnCount 0}",
               lambda r: r.get("id") and r.get("displayName") == "" and r.get("status") == "active" and r.get("turnCount") == 0)
    cid = conversation.get("id", "none")
    question = "What is the total budget in the Q4 Budget document?"
    turn = chat.post(f"/copilot/conversations/{cid}/chat", {"message": {"text": question}, "locationHint": {"timeZone": "Europe/Berlin"}})
    messages = turn.get("messages") or [{}, {}]
    reply = messages[-1] if messages else {}
    ctx.expect(turn, 200, "chat -> 200 copilotConversation with the request echo and a response message",
               lambda r: len(messages) == 2 and messages[0].get("text") == question
               and reply.get("@odata.type") == "#microsoft.graph.copilotConversationResponseMessage" and r.get("turnCount") == 1)
    ctx.check("the answer is grounded in Megan's document ($250,000) and cites it",
              "$250,000" in reply.get("text", "")
              and any(a.get("providerDisplayName") == "Q4 Budget.docx" and a.get("seeMoreWebUrl", "").endswith("Q4%20Budget.docx")
                      for a in reply.get("attributions", [])), reply)
    ctx.check("the conversation takes its displayName from the first prompt", turn.get("displayName", "").startswith("What is the total budget"), turn.get("displayName"))
    follow = chat.post(f"/copilot/conversations/{cid}/chat", {
        "message": {"text": "What is the code name of the Mark 9 launch?"}, "locationHint": {"timeZone": "UTC"},
        "additionalContext": [{"text": f"The Mark 9 launch code name is Falcon-{m}."}]})
    ctx.expect(follow, 200, "second turn: additionalContext grounds the answer and turnCount is 2",
               lambda r: f"Falcon-{m}" in (r.get("messages") or [{}])[-1].get("text", "") and r.get("turnCount") == 2)
    pinned = chat.post(f"/copilot/conversations/{cid}/chat", {
        "message": {"text": "Summarize the booking rules"}, "locationHint": {"timeZone": "UTC"},
        "contextualResources": {"files": [{"uri": "https://contoso.sharepoint.com/sites/hr/Shared%20Documents/Travel%20Policy.docx"}]}})
    ctx.expect(pinned, 200, "contextualResources.files pins the Travel Policy into the grounding (cited)",
               lambda r: any(a.get("providerDisplayName") == "Travel Policy.docx" for a in (r.get("messages") or [{}])[-1].get("attributions", [])))
    stream = chat.post(f"/copilot/conversations/{cid}/chatOverStream", {"message": {"text": "Any budget changes?"}, "locationHint": {"timeZone": "UTC"}})
    events = [json.loads(line[6:]) for line in stream.text.splitlines() if line.startswith("data: ")]
    ctx.expect(stream, 200, "chatOverStream -> text/event-stream whose data events carry the conversation",
               lambda r: "text/event-stream" in r.headers.get("content-type", "") and events and events[-1].get("id") == cid
               and events[-1].get("turnCount") == 4)
    ctx.expect(chat.post(f"/copilot/conversations/{cid}/chat", {"message": {"text": "hi"}}), 400, "chat without locationHint -> 400")
    ctx.expect(chat.post(f"/copilot/conversations/{cid}/chat", {"locationHint": {"timeZone": "UTC"}}), 400, "chat without message.text -> 400")
    adele_chat = ctx.user("adele", CHAT_SCOPES, base=GRAPH_BETA)
    ctx.expect(adele_chat.post(f"/copilot/conversations/{cid}/chat", {"message": {"text": "hi"}, "locationHint": {"timeZone": "UTC"}}), 404,
               "another user cannot continue Megan's conversation (404)")
    partial = ctx.user("diego", [s for s in CHAT_SCOPES if s != "ExternalItem.Read.All"], base=GRAPH_BETA, client=fresh_client(ctx, admin, "chat-partial"))
    ctx.expect(partial.post("/copilot/conversations", {}), 403, "the Chat API needs all seven permissions: missing one -> 403 naming it",
               lambda r: "ExternalItem.Read.All" in r.error.get("message", ""))
    ctx.expect(ctx.app(base=GRAPH_BETA).post("/copilot/conversations", {}), 403, "the Chat API rejects application permissions")

    # ================================================================== AI interaction export (application permission)
    reg = admin.post("/applications", {"displayName": f"e2e compliance export {m}", "signInAudience": "AzureADMyOrg"})
    sp = admin.get(f"/servicePrincipals(appId='{reg.get('appId')}')")
    secret = admin.post(f"/applications/{reg.get('id')}/addPassword", {"passwordCredential": {"displayName": "export"}}).get("secretText")
    app_token = lambda: ctx.token_request({"client_id": reg.get("appId"), "client_secret": secret, "grant_type": "client_credentials",  # noqa: E731
                                           "scope": "https://graph.microsoft.com/.default"}).get("access_token")
    exporter_before = Api(ctx, app_token())
    history_path = f"/copilot/users/{megan_id}/interactionHistory/getAllEnterpriseInteractions"
    ctx.expect(exporter_before.get(history_path), 403, "an app without AiEnterpriseInteraction.Read.All cannot export (403)")
    roles = {r.get("value"): r.get("id") for r in admin.get(f"/servicePrincipals/{GRAPH_SP}?$select=appRoles").get("appRoles", [])}
    grant = admin.post(f"/servicePrincipals/{sp.get('id')}/appRoleAssignments",
                       {"principalId": sp.get("id"), "resourceId": GRAPH_SP, "appRoleId": roles.get("AiEnterpriseInteraction.Read.All")})
    ctx.expect(grant, 201, "cross-feature (Entra): admin grants the AiEnterpriseInteraction.Read.All app role")
    exporter = Api(ctx, app_token())  # app roles are read when the token is issued
    ctx.check("the new app token carries the granted role", "AiEnterpriseInteraction.Read.All" in (exporter.claims.get("roles") or []), exporter.claims.get("roles"))
    exported = exporter.get(history_path)
    mine = [x for x in exported.value if x.get("sessionId") == cid]
    ctx.expect(exported, 200, "the export lists Megan's chat turns (prompt + response) under the conversation's sessionId",
               lambda r: any(x.get("interactionType") == "userPrompt" and x.get("body", {}).get("content") == question for x in mine)
               and any(x.get("interactionType") == "aiResponse" and "$250,000" in x.get("body", {}).get("content", "") for x in mine))
    ctx.check("exported interactions carry appClass, from.user and the response links",
              all(x.get("appClass") for x in mine)
              and any(x.get("from", {}).get("user", {}).get("id") == megan_id for x in mine)
              and any(any(link.get("linkUrl", "").endswith("Q4%20Budget.docx") for link in x.get("links", [])) for x in mine), mine[:2])
    ctx.expect(exporter.get(f"/copilot/users/{adele_id}/interactionHistory/getAllEnterpriseInteractions"), 200,
               "Adele's export does not contain Megan's conversation", lambda r: all(x.get("sessionId") != cid for x in r.value))
    # The export is application-only: there is no delegated AiEnterpriseInteraction.Read.All scope to request...
    ctx.expect(ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "password", "username": USERS["megan"][1], "password": ctx.password,
                                  "scope": "https://graph.microsoft.com/AiEnterpriseInteraction.Read.All"}), 400,
               "Entra rejects a delegated AiEnterpriseInteraction.Read.All request (invalid_scope)", lambda r: r.get("error") == "invalid_scope")
    # ...and a delegated token, whatever its scopes, is refused.
    ctx.expect(megan.get(history_path), 403, "a delegated token cannot export interactions (403)")

    # ================================================================== meeting AI insights
    insights_api = ctx.user("megan", ["OnlineMeetingAiInsight.Read.All"])
    insights = insights_api.get(f"/copilot/users/{megan_id}/onlineMeetings/{RETRO_MEETING}/aiInsights")
    first = insights.value[0] if insights.value else {}
    ctx.expect(insights, 200, "aiInsights for the Q3 retrospective: notes and action items from the transcript",
               lambda r: first.get("meetingNotes") and any("Adele will prepare the Q4 store list" in a.get("text", "") for a in first.get("actionItems", [])))
    ctx.check("callAiInsight carries callId/contentCorrelationId/endDateTime", all(first.get(k) for k in ("id", "callId", "contentCorrelationId", "endDateTime")), first)
    ctx.expect(ctx.user("megan", ["User.Read"], client=fresh_client(ctx, admin, "no-insights")).get(
        f"/copilot/users/{megan_id}/onlineMeetings/{RETRO_MEETING}/aiInsights"), 403, "aiInsights without OnlineMeetingAiInsight.Read.All -> 403")

    # ================================================================== admin catalog (beta)
    catalog = ctx.user("megan", ["CopilotPackages.ReadWrite.All"], base=GRAPH_BETA)
    packages = catalog.get("/copilot/admin/catalog/packages")
    ctx.expect(packages, 200, "catalog lists Microsoft and custom agents",
               lambda r: {"T_researcher", "P_contoso_hr"} <= {p.get("id") for p in r.value})
    ctx.expect(catalog.get("/copilot/admin/catalog/packages/P_contoso_hr"), 200, "GET one package", lambda r: r.get("type") == "custom" and r.get("isBlocked") is False)
    ctx.expect(catalog.post("/copilot/admin/catalog/packages/P_contoso_hr/block", {}), 204, "block a package -> 204")
    ctx.expect(catalog.get("/copilot/admin/catalog/packages/P_contoso_hr"), 200, "the package is blocked", lambda r: r.get("isBlocked") is True)
    reader = ctx.user("adele", ["CopilotPackages.Read.All"], base=GRAPH_BETA)
    ctx.expect(reader.get("/copilot/admin/catalog/packages?$filter=isBlocked eq true"), 200, "CopilotPackages.Read.All lists ($filter isBlocked)",
               lambda r: [p.get("id") for p in r.value] == ["P_contoso_hr"])
    ctx.expect(reader.post("/copilot/admin/catalog/packages/P_contoso_hr/unblock", {}), 403, "CopilotPackages.Read.All cannot unblock (403)")
    ctx.expect(catalog.post("/copilot/admin/catalog/packages/P_contoso_hr/unblock", {}), 204, "unblock -> 204")
    ctx.expect(catalog.get("/copilot/admin/catalog/packages/P_contoso_hr"), 200, "the package is available again", lambda r: r.get("isBlocked") is False)
    removal = catalog.delete("/copilot/admin/catalog/packages/P_contoso_hr")
    ctx.check("packages cannot be deleted through the API (request refused, package still listed)",
              removal.status >= 400 and catalog.get("/copilot/admin/catalog/packages/P_contoso_hr").status == 200, removal)

    # ================================================================== licensing
    # The Copilot APIs serve users who hold a Microsoft 365 Copilot licence. The tenant owns the subscription
    # (/subscribedSkus), a user gets it through assignLicense, and assignedLicenses / assignedPlans / licenseDetails follow.
    copilot_sku, chat_plan = "639dec6b-bb19-468b-871c-c5c441c4b0cb", "3f30311c-6b1e-48a4-ab79-725b469da960"
    lic = ctx.user("megan", ["User.ReadWrite.All", "LicenseAssignment.ReadWrite.All", "Organization.Read.All"])
    skus = lic.get("/subscribedSkus")
    sku = next((s for s in skus.value if s.get("skuId") == copilot_sku), {})
    ctx.expect(skus, 200, "GET /subscribedSkus lists Microsoft_365_Copilot with its service plans, prepaid and consumed units",
               lambda r: sku.get("skuPartNumber") == "Microsoft_365_Copilot" and sku.get("capabilityStatus") == "Enabled"
               and sku.get("prepaidUnits", {}).get("enabled", 0) >= sku.get("consumedUnits", -1) >= 6
               and chat_plan in [p.get("servicePlanId") for p in sku.get("servicePlans", [])]
               and all(not k.startswith("_") for k in sku))
    ctx.expect(lic.get(f"/subscribedSkus/{sku.get('id')}"), 200, "GET /subscribedSkus/{id} ({tenant id}_{sku id})",
               lambda r: r.get("id") == f"{TENANT}_{copilot_sku}")
    ctx.expect(lic.post("/subscribedSkus", {"skuId": str(uuid.uuid4())}), 405, "subscriptions are bought, not created through Graph (POST -> 405)")
    megan_details = lic.get(f"/users/{megan_id}/licenseDetails")
    ctx.expect(megan_details, 200, "Megan's licenseDetails name the Copilot licence and its plans (provisioningStatus Success)",
               lambda r: any(d.get("skuId") == copilot_sku and d.get("skuPartNumber") == "Microsoft_365_Copilot"
                             and {"servicePlanId": chat_plan, "servicePlanName": "M365_COPILOT_BUSINESS_CHAT", "provisioningStatus": "Success",
                                  "appliesTo": "User"} in d.get("servicePlans", []) for d in r.value))
    ctx.expect(lic.get(f"/users/{megan_id}?$select=id,assignedLicenses,assignedPlans"), 200,
               "Megan's assignedLicenses carry the SKU, her assignedPlans the enabled Copilot plan (service MicrosoftCopilot)",
               lambda r: copilot_sku in [x.get("skuId") for x in r.get("assignedLicenses", [])]
               and any(p.get("servicePlanId") == chat_plan and p.get("capabilityStatus") == "Enabled" and p.get("service") == "MicrosoftCopilot"
                       for p in r.get("assignedPlans", [])))

    # A new employee has no licence: every Copilot API refuses her until an administrator assigns one.
    upn = f"nolicence-{m}@contoso.com"
    hired = lic.post("/users", {"accountEnabled": True, "displayName": f"No Licence {m}", "mailNickname": f"nolicence-{m}", "userPrincipalName": upn,
                                "passwordProfile": {"password": ctx.password, "forceChangePasswordNextSignIn": False}})
    ctx.expect(hired, 201, "POST /users: a new user starts without licences", lambda r: r.get("id"))
    new_id = hired.get("id")
    newcomer = ctx.user(upn, ["Files.Read.All", "Sites.Read.All", "ExternalItem.Read.All"])
    newcomer_chat = ctx.user(upn, CHAT_SCOPES, base=GRAPH_BETA)
    unlicensed = lambda r: r.error.get("code") == "Forbidden" and "does not have valid license" in r.error.get("message", "")  # noqa: E731
    ctx.expect(retrieve(newcomer, "vacation days", "sharePoint"), 403,
               "retrieval without a Copilot licence -> 403 'Authorization Failed - User does not have valid license'", unlicensed)
    ctx.expect(newcomer_chat.post("/copilot/conversations", {}), 403, "the Chat API without a Copilot licence -> 403", unlicensed)
    ctx.expect(ctx.user(upn, ["OnlineMeetingAiInsight.Read.All"]).get(f"/copilot/users/{megan_id}/onlineMeetings/{RETRO_MEETING}/aiInsights"),
               (403, 404), "meeting AI insights without a Copilot licence -> refused")
    newcomer_wiq = ctx.user(upn, ["WorkIQAgent.Ask"], base="https://workiq.svc.cloud.microsoft", resource="api://workiq.svc.cloud.microsoft")
    wiq_conversation = newcomer_wiq.post("/rest/conversations", {})
    ctx.expect(wiq_conversation, 201, "Work IQ REST: a conversation can be opened without the licence...")
    ctx.expect(newcomer_wiq.post(f"/rest/conversations/{wiq_conversation.get('id')}/chat", {"message": {"text": "hi"}, "locationHint": {"timeZone": "UTC"}}),
               403, "...but a Work IQ chat turn without a Copilot licence -> 403", unlicensed)
    grant = {"addLicenses": [{"skuId": copilot_sku, "disabledPlans": []}], "removeLicenses": []}
    ctx.expect(lic.post(f"/users/{new_id}/assignLicense", grant), 400, "assignLicense before usageLocation is set -> 400 (invalid usage location)",
               lambda r: r.error.get("code") == "Request_BadRequest" and "usage location" in r.error.get("message", ""))
    ctx.expect(lic.patch(f"/users/{new_id}", {"usageLocation": "DE"}), 204, "PATCH usageLocation -> 204")
    ctx.expect(lic.post(f"/users/{new_id}/assignLicense", {"addLicenses": [{"skuId": str(uuid.uuid4())}], "removeLicenses": []}), 400,
               "assignLicense with a SKU the tenant does not own -> 400", lambda r: "valid company License" in r.error.get("message", ""))
    ctx.expect(lic.post(f"/users/{new_id}/assignLicense", {"addLicenses": [{"skuId": copilot_sku}]}), 400,
               "assignLicense without removeLicenses -> 400 (both collections are required)")
    ctx.expect(lic.patch(f"/users/{new_id}", {"assignedLicenses": [{"skuId": copilot_sku}]}), 400,
               "PATCH cannot assign a licence (assignedLicenses is read-only -> 400)")
    ctx.check("...the PATCH left the user without licences", lic.get(f"/users/{new_id}?$select=assignedLicenses").get("assignedLicenses") == [],
              lic.get(f"/users/{new_id}?$select=assignedLicenses"))
    ctx.expect(ctx.user("adele", ["User.Read"], client=fresh_client(ctx, admin, "no-licence-admin")).post(f"/users/{new_id}/assignLicense", grant), 403,
               "assignLicense without LicenseAssignment.ReadWrite.All / User.ReadWrite.All -> 403 Authorization_RequestDenied",
               lambda r: r.error.get("code") == "Authorization_RequestDenied")
    before = sku.get("consumedUnits")
    assigned = lic.post(f"/users/{new_id}/assignLicense", grant)
    ctx.expect(assigned, 200, "assignLicense -> 200 with the user, who now holds the licence",
               lambda r: r.get("id") == new_id and [x.get("skuId") for x in r.get("assignedLicenses", [])] == [copilot_sku]
               and "passwordProfile" not in r.json and all(not k.startswith("_") for k in r.json))
    ctx.expect(lic.get(f"/subscribedSkus/{sku.get('id')}"), 200, "consumedUnits of the subscription went up by one",
               lambda r: r.get("consumedUnits") == before + 1)
    ctx.expect(lic.get(f"/users/{new_id}/licenseDetails"), 200, "her licenseDetails list the Copilot licence",
               lambda r: [d.get("skuId") for d in r.value] == [copilot_sku])
    ctx.expect(retrieve(newcomer, "How many vacation days do employees get per year?", "sharePoint"), 200,
               "with the licence the same token retrieves (the licence is read per request, not from the token)",
               lambda r: any("Employee%20Handbook" in u for u in urls(r)))
    ctx.expect(newcomer_chat.post("/copilot/conversations", {}), 201, "with the licence the Chat API opens a conversation")
    # Disabling the chat plan inside the licence takes Copilot away again; so does removing the licence.
    ctx.expect(lic.post(f"/users/{new_id}/assignLicense", {"addLicenses": [{"skuId": copilot_sku, "disabledPlans": [chat_plan]}], "removeLicenses": []}), 200,
               "assignLicense again with disabledPlans [M365_COPILOT_BUSINESS_CHAT] -> 200, the plan leaves assignedPlans",
               lambda r: chat_plan not in [p.get("servicePlanId") for p in r.get("assignedPlans", [])]
               and [x.get("disabledPlans") for x in r.get("assignedLicenses", [])] == [[chat_plan]])
    ctx.expect(lic.get(f"/users/{new_id}/licenseDetails"), 200, "licenseDetails mark the disabled plan (provisioningStatus Disabled)",
               lambda r: [p.get("provisioningStatus") for d in r.value for p in d.get("servicePlans", []) if p.get("servicePlanId") == chat_plan] == ["Disabled"])
    ctx.expect(retrieve(newcomer, "vacation days", "sharePoint"), 403, "with the Copilot chat plan disabled -> 403 again", unlicensed)
    ctx.expect(lic.post(f"/users/{new_id}/assignLicense", {"addLicenses": [], "removeLicenses": [copilot_sku]}), 200,
               "removeLicenses -> 200, no licences left", lambda r: r.get("assignedLicenses") == [] and r.get("assignedPlans") == [])
    ctx.expect(lic.post(f"/users/{new_id}/assignLicense", {"addLicenses": [], "removeLicenses": [copilot_sku]}), 400,
               "removing a licence the user does not hold -> 400", lambda r: "does not have a corresponding license" in r.error.get("message", ""))
    ctx.expect(lic.get(f"/subscribedSkus/{sku.get('id')}"), 200, "consumedUnits is back", lambda r: r.get("consumedUnits") == before)
    ctx.expect(lic.delete(f"/users/{new_id}"), 204, "cleanup: delete the user")
