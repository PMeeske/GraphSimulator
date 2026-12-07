"""Microsoft Work IQ end to end over its three protocols on workiq.svc.cloud.microsoft: the MCP server (initialize,
tools/list, read tools that reach Microsoft Graph on behalf of the user, grounded ask/retrieve, discovery tools,
mutation tools blocked by tenant policy, JSON-RPC edge cases), the A2A agent (agent card, v0.3 message/send and v1.0
SendMessage, tasks), and the REST conversations API; token audience/scope rules (RFC 9728 challenge) and the
cross-feature effects on Graph (OBO identity, Copilot catalog blocking, interaction export)."""
import base64
import json

from harness import AGENT_APP, USERS, Api, seed_app_secret

NAME = "workiq"
TITLE = "Work IQ: MCP tools (fetch/ask/retrieve/discovery, blocked mutations), A2A v0.3 + v1.0, REST chat, token rules"

WORKIQ = "https://workiq.svc.cloud.microsoft"
RESOURCE = "api://workiq.svc.cloud.microsoft"
MCP_HEADERS = {"Accept": "application/json, text/event-stream", "MCP-Protocol-Version": "2025-06-18"}
GRAPH_SP = "f2c1b0a3-0000-4000-8000-00000000000a"


class Mcp:
    """Tiny MCP (Streamable HTTP, JSON responses) client over an authenticated Api."""

    def __init__(self, api):
        self.api, self.next_id, self.session = api, 0, None

    def raw(self, payload, headers=None):
        extra = dict(MCP_HEADERS, **({"Mcp-Session-Id": self.session} if self.session else {}), **(headers or {}))
        return self.api.post("/mcp", payload, headers=extra)

    def rpc(self, method, params=None):
        self.next_id += 1
        return self.raw({"jsonrpc": "2.0", "id": self.next_id, "method": method, "params": params or {}})

    def call(self, name, arguments):
        response = self.rpc("tools/call", {"name": name, "arguments": arguments})
        return response, (response.get("result") or {})


def structured(result):
    """A tool result's payload: structuredContent, else the JSON text content."""
    if isinstance(result.get("structuredContent"), dict):
        return result["structuredContent"]
    try:
        return json.loads((result.get("content") or [{}])[0].get("text", ""))
    except ValueError:
        return {}


def run(ctx):
    m = ctx.marker
    megan_id = USERS["megan"][0]
    t = ctx.transport
    megan_wiq = ctx.user("megan", ["WorkIQAgent.Ask"], base=WORKIQ, resource=RESOURCE)
    graph = ctx.user("megan", ["Mail.ReadWrite", "Mail.Send", "Calendars.ReadWrite", "Files.ReadWrite.All", "Application.ReadWrite.All",
                               "AppRoleAssignment.ReadWrite.All"])
    ctx.check("Work IQ token: audience api://workiq.svc.cloud.microsoft, scope WorkIQAgent.Ask",
              megan_wiq.claims.get("aud") == RESOURCE and megan_wiq.claims.get("scp") == "WorkIQAgent.Ask", megan_wiq.claims)

    # ------------------------------------------------------------------ discovery + token rules
    prm = megan_wiq.get("/.well-known/oauth-protected-resource")
    ctx.expect(prm, 200, "RFC 9728 protected-resource metadata names the resource, the tenant authority and the scope",
               lambda r: r.get("resource") == RESOURCE and r.get("scopes_supported") == [f"{RESOURCE}/WorkIQAgent.Ask"]
               and any("login.microsoftonline.com" in a for a in r.get("authorization_servers", [])))
    graph_token = ctx.user("megan", ["User.Read"]).token
    wrong = t.request("POST", f"{WORKIQ}/mcp", dict(MCP_HEADERS, Authorization=f"Bearer {graph_token}", **{"Content-Type": "application/json"}),
                      json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/list"}).encode())
    ctx.expect(wrong, 401, "a Microsoft Graph token is rejected (401) with an RFC 9728 WWW-Authenticate challenge",
               lambda r: 'resource_metadata="https://workiq.svc.cloud.microsoft/.well-known/oauth-protected-resource"' in r.headers.get("www-authenticate", "")
               and "audience" in r.error.get("message", "").lower())
    app_token = ctx.token_request({"client_id": AGENT_APP, "client_secret": seed_app_secret(AGENT_APP), "grant_type": "client_credentials",
                                   "scope": f"{RESOURCE}/.default"})
    app_mcp = Mcp(Api(ctx, app_token.get("access_token"), base=WORKIQ))
    ctx.expect(app_mcp.rpc("tools/list"), 403, "Work IQ is delegated-only: an app-only token -> 403")
    ctx.expect(t.request("GET", "https://graph.microsoft.com/v1.0/me", {"Authorization": f"Bearer {megan_wiq.token}", "Accept": "application/json"}),
               401, "...and a Work IQ token is not accepted by Microsoft Graph (audience)")

    # ------------------------------------------------------------------ MCP lifecycle
    mcp = Mcp(megan_wiq)
    init = mcp.rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "e2e", "version": "1.0"}})
    ctx.expect(init, 200, "initialize: negotiated protocolVersion, tools capability, serverInfo workiq-remote and an Mcp-Session-Id",
               lambda r: r.get("result", {}).get("protocolVersion") == "2025-06-18" and r.get("result", {}).get("serverInfo", {}).get("name") == "workiq-remote"
               and "tools" in r.get("result", {}).get("capabilities", {}) and r.headers.get("mcp-session-id"))
    mcp.session = init.headers.get("mcp-session-id")
    ctx.expect(mcp.raw({"jsonrpc": "2.0", "method": "notifications/initialized"}), 202, "notifications/initialized -> 202 Accepted (no body)")
    ctx.expect(mcp.rpc("initialize", {"protocolVersion": "1999-01-01", "capabilities": {}, "clientInfo": {"name": "old", "version": "0"}}), 200,
               "an unknown protocolVersion is answered with the server's own version", lambda r: r.get("result", {}).get("protocolVersion") not in (None, "1999-01-01"))
    tools = mcp.rpc("tools/list")
    listed = {x.get("name"): x for x in tools.get("result", {}).get("tools", [])}
    ctx.expect(tools, 200, "tools/list publishes the Work IQ tools with input schemas",
               lambda r: {"fetch", "fetch_blob", "ask", "retrieve", "search_paths", "get_schema", "list_agents", "create_entity", "update_entity",
                          "delete_entity", "do_action", "call_function"} <= set(listed)
               and listed["fetch"].get("inputSchema", {}).get("required") == ["entityUrls"])
    ctx.check("read tools are annotated readOnlyHint, delete_entity destructiveHint",
              listed.get("fetch", {}).get("annotations", {}).get("readOnlyHint") is True
              and listed.get("delete_entity", {}).get("annotations", {}).get("destructiveHint") is True, listed.get("delete_entity"))
    ctx.expect(mcp.rpc("ping"), 200, "ping -> empty result", lambda r: r.get("result") == {})
    ctx.expect(mcp.rpc("resources/read", {"uri": "x"}), 200, "unknown method -> JSON-RPC -32601", lambda r: r.get("error", {}).get("code") == -32601)
    ctx.expect(mcp.raw({"id": 9, "method": "tools/list"}), 200, "missing jsonrpc 2.0 -> -32600", lambda r: r.get("error", {}).get("code") == -32600)
    batch = mcp.raw([{"jsonrpc": "2.0", "id": "a", "method": "ping"}, {"jsonrpc": "2.0", "method": "notifications/cancelled"},
                     {"jsonrpc": "2.0", "id": "b", "method": "tools/list"}])
    ctx.expect(batch, 200, "a JSON-RPC batch gets one response per request (notifications excluded), in order",
               lambda r: isinstance(r.json, list) and [x.get("id") for x in r.json] == ["a", "b"])
    ctx.expect(t.request("GET", f"{WORKIQ}/mcp", dict(MCP_HEADERS, Authorization=f"Bearer {megan_wiq.token}")), 405,
               "GET /mcp (SSE stream) is not offered: 405 with Allow", lambda r: "POST" in r.headers.get("allow", ""))

    # ------------------------------------------------------------------ read tools reach Graph on behalf of the user
    subject = f"Work IQ e2e {m}"
    ctx.expect(graph.post("/me/sendMail", {"message": {"subject": subject, "body": {"contentType": "text", "content": f"The Falcon kickoff moved to Thursday {m}."},
                                                       "toRecipients": [{"emailAddress": {"address": "megan@contoso.com"}}]}}), 202,
               "setup (Graph): Megan mails herself a note about the Falcon kickoff")
    response, result = mcp.call("fetch", {"entityUrls": [f"/me/messages?$filter=subject eq '{subject}'&$select=subject,from",
                                                         "/me/drive/root:/Projects/Q4 Budget.docx"]})
    payload = structured(result)
    found = (payload.get("results") or [{}, {}])
    ctx.expect(response, 200, "fetch reads Graph as Megan: her new mail (OData $filter/$select) and a drive item by path",
               lambda r: result.get("isError") is False and found[0].get("statusCode") == 200
               # /me/messages spans all folders: the Sent Items copy and the delivered Inbox copy
               and sorted(x.get("subject") for x in found[0].get("data", {}).get("value", [])) == [subject, subject]
               and found[1].get("data", {}).get("name") == "Q4 Budget.docx")
    _, missing = mcp.call("fetch", {"entityUrls": ["/me/messages/AAMkDoesNotExist"]})
    ctx.check("fetch reports a Graph 404 per URL instead of failing the call",
              missing.get("isError") is False and (structured(missing).get("results") or [{}])[0].get("statusCode") == 404, missing)
    _, blob = mcp.call("fetch_blob", {"path": "/me/drive/root:/notes.txt:/content"})
    blob_data = structured(blob)
    ctx.check("fetch_blob returns the file as base64 with its name, type and size",
              blob_data.get("blobName") == "notes.txt" and blob_data.get("contentType") == "text/plain"
              and base64.b64decode(blob_data.get("base64Content") or "").decode().startswith("Call Lynne about the Mark 9")
              and blob_data.get("sizeBytes") == len(base64.b64decode(blob_data.get("base64Content") or "")), blob_data)
    _, function = mcp.call("call_function", {"functionUrl": "/me/calendarView?startDateTime=2020-01-01T00:00:00Z&endDateTime=2100-01-01T00:00:00Z&$select=subject"})
    ctx.check("call_function (read-only) runs a Graph function: calendarView lists the seeded meetings",
              function.get("isError") is False and "Mark 9 launch sync" in [e.get("subject") for e in structured(function).get("data", {}).get("value", [])],
              function)
    _, paths = mcp.call("search_paths", {"filter": "todo"})
    ctx.check("search_paths discovers Graph routes", any(p.endswith("/todo/lists") for p in structured(paths).get("paths", [])), paths)
    _, schema = mcp.call("get_schema", {"path": "/me/events", "operationType": "create"})
    ctx.check("get_schema describes the entity behind a path", structured(schema).get("entityType") == "microsoft.graph.event"
              and "subject" in structured(schema).get("properties", {}) and structured(schema).get("operationType") == "create", schema)
    _, no_schema = mcp.call("get_schema", {"path": "/nothing/here"})
    ctx.check("get_schema on an unknown path is a tool error (isError)", no_schema.get("isError") is True, no_schema)
    _, args_missing = mcp.call("fetch", {})
    ctx.check("a missing required argument is a tool error naming it", args_missing.get("isError") is True
              and "entityUrls" in (args_missing.get("content") or [{}])[0].get("text", ""), args_missing)
    ctx.expect(mcp.rpc("tools/call", {"name": "format_disk", "arguments": {}}), 200, "unknown tool -> JSON-RPC -32602",
               lambda r: r.get("error", {}).get("code") == -32602)

    # OBO identity: Adele's Work IQ session cannot read Megan's private file through fetch.
    adele_mcp = Mcp(ctx.user("adele", ["WorkIQAgent.Ask"], base=WORKIQ, resource=RESOURCE))
    q4 = graph.get("/me/drive/root:/Projects/Q4 Budget.docx")
    _, denied = adele_mcp.call("fetch", {"entityUrls": [f"/users/{megan_id}/drive/items/{q4.get('id')}"]})
    ctx.check("fetch runs as the calling user: Adele gets Graph 403 for Megan's private file",
              (structured(denied).get("results") or [{}])[0].get("statusCode") == 403, denied)

    # ------------------------------------------------------------------ mutations are blocked by tenant policy
    _, create = mcp.call("create_entity", {"parentUrl": "/me/events", "jsonBody": json.dumps({"subject": f"Blocked {m}"})})
    ctx.check("create_entity is refused by tenant policy (isError, MutationBlocked)",
              create.get("isError") is True and structured(create).get("error", {}).get("code") == "MutationBlocked", create)
    ctx.expect(graph.get(f"/me/events?$filter=subject eq 'Blocked {m}'"), 200, "...and nothing was created in Megan's calendar",
               lambda r: r.value == [])
    _, send = mcp.call("do_action", {"actionUrl": "/me/sendMail", "jsonBody": json.dumps({"message": {"subject": "x"}})})
    ctx.check("do_action (sendMail) is blocked too", send.get("isError") is True, send)
    for tool, args in (("update_entity", {"entityUrl": "/me", "jsonBody": "{}"}), ("delete_entity", {"entityUrl": "/me/messages/x"})):
        _, blocked = mcp.call(tool, args)
        ctx.check(f"{tool} is blocked by tenant policy", blocked.get("isError") is True, blocked)

    # ------------------------------------------------------------------ grounded ask / retrieve
    _, ask = mcp.call("ask", {"question": f"When did the Falcon kickoff move to {m}?", "timeZone": "Europe/Berlin"})
    answer = structured(ask)
    ctx.check("ask answers from Megan's fresh mail and returns a conversationId",
              ask.get("isError") is False and "Thursday" in answer.get("response", "") and answer.get("conversationId"), answer)
    _, follow = mcp.call("ask", {"question": "What is the total Q4 budget?", "conversationId": answer.get("conversationId")})
    ctx.check("a follow-up keeps the conversationId and grounds on the Q4 budget document",
              structured(follow).get("conversationId") == answer.get("conversationId") and "$250,000" in structured(follow).get("response", ""), follow)
    _, retrieved = mcp.call("retrieve", {"query": "vacation days per year", "capabilities": [{"name": "OneDriveAndSharePoint"}]})
    hits = structured(retrieved).get("results", [])
    ctx.check("retrieve (OneDriveAndSharePoint) returns ranked driveItem snippets with relevance scores",
              hits and hits[0].get("type") == "driveItem" and hits[0].get("title") == "Employee Handbook.docx"
              and "25 days" in hits[0].get("snippet", "") and all(h.get("type") == "driveItem" for h in hits), hits[:2])
    _, mail_only = mcp.call("retrieve", {"query": f"Falcon kickoff {m}", "capabilities": [{"name": "Email"}]})
    ctx.check("retrieve (Email) is limited to messages", structured(mail_only).get("results")
              and all(h.get("type") == "message" for h in structured(mail_only).get("results", [])), mail_only)

    # ------------------------------------------------------------------ cross-feature: catalog blocking hides agents
    catalog = ctx.user("megan", ["CopilotPackages.ReadWrite.All"], base="https://graph.microsoft.com/beta")
    _, agents = mcp.call("list_agents", {})
    ctx.check("list_agents lists the catalog agents", "P_contoso_hr" in [a.get("id") for a in structured(agents).get("agents", [])], agents)
    catalog.post("/copilot/admin/catalog/packages/P_contoso_hr/block", {})
    _, after_block = mcp.call("list_agents", {})
    ctx.check("after an admin blocks the package in Graph, Work IQ no longer offers that agent",
              "P_contoso_hr" not in [a.get("id") for a in structured(after_block).get("agents", [])], after_block)
    catalog.post("/copilot/admin/catalog/packages/P_contoso_hr/unblock", {})
    _, after_unblock = mcp.call("list_agents", {})
    ctx.check("unblocking brings it back", "P_contoso_hr" in [a.get("id") for a in structured(after_unblock).get("agents", [])], after_unblock)

    # ------------------------------------------------------------------ A2A
    card = megan_wiq.get("/.well-known/agent-card.json")
    ctx.expect(card, 200, "agent card: name, JSONRPC endpoint under /a2a/, skills and an Entra oauth2 security scheme",
               lambda r: r.get("name") == "Work IQ" and r.get("url") == f"{WORKIQ}/a2a/" and r.get("preferredTransport") == "JSONRPC"
               and r.get("skills", [{}])[0].get("id") == "workiq.ask" and r.get("securitySchemes", {}).get("entra", {}).get("type") == "oauth2")
    v03 = megan_wiq.post("/a2a/", {"jsonrpc": "2.0", "id": "r1", "method": "message/send", "params": {"message": {
        "role": "user", "messageId": f"m-{m}", "kind": "message", "parts": [{"kind": "text", "text": "What is the total Q4 budget?"}]}}})
    task = v03.get("result") or {}
    ctx.expect(v03, 200, "A2A v0.3 message/send -> completed task with an Answer artifact grounded in Megan's data",
               lambda r: task.get("kind") == "task" and task.get("status", {}).get("state") == "completed"
               and "$250,000" in (task.get("artifacts") or [{}])[0].get("parts", [{}])[0].get("text", "")
               and [h.get("role") for h in task.get("history", [])] == ["user", "agent"])
    ctx.expect(megan_wiq.post("/a2a/", {"jsonrpc": "2.0", "id": "r2", "method": "tasks/get", "params": {"id": task.get("id")}}), 200,
               "tasks/get returns the stored task", lambda r: r.get("result", {}).get("id") == task.get("id"))
    ctx.expect(megan_wiq.post("/a2a/", {"jsonrpc": "2.0", "id": "r3", "method": "tasks/cancel", "params": {"id": task.get("id")}}), 200,
               "tasks/cancel on a completed task -> -32002 (not cancelable)", lambda r: r.get("error", {}).get("code") in (-32002, "-32002"))
    adele_wiq = ctx.user("adele", ["WorkIQAgent.Ask"], base=WORKIQ, resource=RESOURCE)
    ctx.expect(adele_wiq.post("/a2a/", {"jsonrpc": "2.0", "id": "r4", "method": "tasks/get", "params": {"id": task.get("id")}}), 200,
               "another user cannot read Megan's task (-32001 task not found)", lambda r: r.get("error", {}).get("code") in (-32001, "-32001"))
    ctx.expect(megan_wiq.post("/a2a/", {"jsonrpc": "2.0", "id": "r5", "method": "message/stream", "params": {"message": {
        "role": "user", "messageId": "s", "parts": [{"kind": "text", "text": "hi"}]}}}), 200,
               "message/stream is not supported (capabilities.streaming false) -> -32004", lambda r: r.get("error", {}).get("code") in (-32004, "-32004"))
    ctx.expect(megan_wiq.post("/a2a/", {"jsonrpc": "2.0", "id": "r6", "method": "message/send", "params": {"message": {
        "role": "user", "messageId": "f", "parts": [{"kind": "file", "file": {"uri": "https://contoso.com/a.pdf"}}]}}}), 200,
               "non-text parts -> -32005 (content type not supported)", lambda r: r.get("error", {}).get("code") in (-32005, "-32005"))
    v1 = megan_wiq.post("/a2a/", {"jsonrpc": "2.0", "id": "v1", "method": "SendMessage", "params": {"message": {
        "role": "ROLE_USER", "messageId": f"v1-{m}", "contextId": task.get("contextId"), "parts": [{"text": "How many vacation days do employees get?"}]}}},
        headers={"A2A-Version": "1.0"})
    v1_task = (v1.get("result") or {}).get("task") or {}
    ctx.expect(v1, 200, "A2A v1.0 SendMessage -> {task} with TASK_STATE_COMPLETED, ROLE_AGENT and the same contextId",
               lambda r: v1_task.get("status", {}).get("state") == "TASK_STATE_COMPLETED" and v1_task.get("contextId") == task.get("contextId")
               and v1_task.get("history", [{}, {}])[-1].get("role") == "ROLE_AGENT"
               and "25 days" in (v1_task.get("artifacts") or [{}])[0].get("parts", [{}])[0].get("text", ""))

    # ------------------------------------------------------------------ REST conversations
    conv = megan_wiq.post("/rest/conversations", {})
    ctx.expect(conv, 201, "REST: POST /rest/conversations -> 201 conversation", lambda r: r.get("status") == "active" and r.get("turnCount") == 0)
    rest_turn = megan_wiq.post(f"/rest/conversations/{conv.get('id')}/chat", {"message": {"text": f"When is the Falcon kickoff {m}?"},
                                                                               "locationHint": {"timeZone": "UTC"}})
    ctx.expect(rest_turn, 200, "REST chat answers from Megan's mail with citations",
               lambda r: "Thursday" in (r.get("messages") or [{}])[-1].get("text", "") and (r.get("messages") or [{}])[-1].get("attributions"))
    stream = megan_wiq.post(f"/rest/beta/conversations/{conv.get('id')}/chatOverStream", {"message": {"text": "And the Q4 budget?"}})
    ctx.expect(stream, 200, "REST chatOverStream (beta path) streams the turn as server-sent events",
               lambda r: "text/event-stream" in r.headers.get("content-type", "") and '"turnCount":2' in r.text)
    ctx.expect(adele_wiq.post(f"/rest/conversations/{conv.get('id')}/chat", {"message": {"text": "hi"}}), 404,
               "Adele cannot continue Megan's REST conversation (404)")

    # ------------------------------------------------------------------ cross-feature: Work IQ turns reach the interaction export
    reg = graph.post("/applications", {"displayName": f"e2e workiq export {m}", "signInAudience": "AzureADMyOrg"})
    sp = graph.get(f"/servicePrincipals(appId='{reg.get('appId')}')")
    secret = graph.post(f"/applications/{reg.get('id')}/addPassword", {"passwordCredential": {"displayName": "export"}}).get("secretText")
    roles = {r.get("value"): r.get("id") for r in graph.get(f"/servicePrincipals/{GRAPH_SP}?$select=appRoles").get("appRoles", [])}
    graph.post(f"/servicePrincipals/{sp.get('id')}/appRoleAssignments",
               {"principalId": sp.get("id"), "resourceId": GRAPH_SP, "appRoleId": roles.get("AiEnterpriseInteraction.Read.All")})
    exporter = ctx.app(client=reg.get("appId"), secret=secret)
    exported = exporter.get(f"/copilot/users/{megan_id}/interactionHistory/getAllEnterpriseInteractions")
    workiq_prompts = [x.get("body", {}).get("content") for x in exported.value
                      if x.get("appClass") == "IPM.SkypeTeams.Message.Copilot.WorkIQ" and x.get("interactionType") == "userPrompt"]
    ctx.expect(exported, 200, "the Copilot interaction export records Megan's Work IQ prompts (MCP ask, A2A, REST) with the Work IQ appClass",
               lambda r: f"When did the Falcon kickoff move to {m}?" in workiq_prompts and f"When is the Falcon kickoff {m}?" in workiq_prompts
               and "What is the total Q4 budget?" in workiq_prompts)

    ctx.expect(mcp.api.call("DELETE", "/mcp", headers={"Mcp-Session-Id": mcp.session or ""}), (200, 204, 405), "DELETE /mcp ends the session")
    # No token: nothing is served as a default user. MCP and A2A answer 401 with the RFC 9728 challenge an MCP client
    # needs to find the authorization server; the metadata documents themselves are public.
    challenge = 'resource_metadata="https://workiq.svc.cloud.microsoft/.well-known/oauth-protected-resource"'
    no_token = t.request("POST", f"{WORKIQ}/mcp", dict(MCP_HEADERS, **{"Content-Type": "application/json"}),
                         json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/list"}).encode())
    ctx.expect(no_token, 401, "MCP without a token -> 401 with WWW-Authenticate: Bearer resource_metadata=...",
               lambda r: challenge in r.headers.get("www-authenticate", ""))
    no_token_a2a = t.request("POST", f"{WORKIQ}/a2a/", {"Content-Type": "application/json", "Accept": "application/json"},
                             json.dumps({"jsonrpc": "2.0", "id": 1, "method": "message/send", "params": {"message": {
                                 "role": "user", "messageId": f"anon-{m}", "parts": [{"kind": "text", "text": "hi"}]}}}).encode())
    ctx.expect(no_token_a2a, 401, "A2A without a token -> 401 with the same challenge", lambda r: challenge in r.headers.get("www-authenticate", ""))
    ctx.expect(ctx.anonymous(WORKIQ).get("/rest/conversations"), 401, "Work IQ REST without a token -> 401")
    ctx.expect(ctx.anonymous(WORKIQ).get("/.well-known/oauth-protected-resource"), 200,
               "the protected-resource metadata is public (no token)", lambda r: r.get("resource") == RESOURCE)
    ctx.expect(ctx.anonymous(WORKIQ).get("/.well-known/agent-card.json"), 200, "the A2A agent card is public (no token)",
               lambda r: r.get("name") == "Work IQ")

