"""Microsoft Teams through Microsoft Graph (v1.0): team creation and its Microsoft 365 group, channels, channel messages
with replies, mentions, reactions, soft delete and delta, team membership enforcement, archive, chats (1:1 uniqueness,
group chats, members, read state, hide), presence, installed apps, an app-only archiver (getAllMessages), and the Adele
persona agent answering Megan in their 1:1 chat. Cross-feature: team membership is group membership, deleting the
group deletes the team."""
import re
import time

from harness import GRAPH, PUBLIC_CLIENT, SALES_TEAM, TENANT, USERS, Api

NAME = "teams"
TITLE = "Teams: teams, channels, messages, chats, presence, apps, archive, persona agent"

ECHO_APP = "0d8c6b1e-3f2a-4b5c-9d7e-8f1a2b3c4d5e"          # Teams app (catalog id) of Echo Bot
GRAPH_SP = "f2c1b0a3-0000-4000-8000-00000000000a"           # Microsoft Graph service principal (seed)


def member(user_id, roles=()):
    return {"@odata.type": "#microsoft.graph.aadUserConversationMember", "roles": list(roles),
            "user@odata.bind": f"{GRAPH}/users('{user_id}')"}


def user_ids(items):
    return {m.get("userId") for m in items}


def ids(items):
    return {x.get("id") for x in items}


def poll(fetch, predicate, tries=25, delay=0.2):
    value = None
    for _ in range(tries):
        value = fetch()
        if predicate(value):
            return value
        time.sleep(delay)
    return value


def fresh_api(ctx, admin, label, user, scopes):
    app = admin.post("/applications", {"displayName": f"e2e teams {label} {ctx.marker}", "isFallbackPublicClient": True,
                                       "publicClient": {"redirectUris": ["http://localhost"]}})
    r = ctx.token_request({"client_id": app.get("appId"), "grant_type": "password", "username": USERS[user][1], "password": ctx.password,
                           "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})
    return Api(ctx, r.get("access_token"))


def run(ctx):
    megan_id, adele_id, alex_id, diego_id, lynne_id = (USERS[u][0] for u in ("megan", "adele", "alex", "diego", "lynne"))
    megan = ctx.user("megan", ["Team.Create", "TeamSettings.ReadWrite.All", "Group.ReadWrite.All", "TeamMember.ReadWrite.All",
                               "Channel.Create", "ChannelSettings.ReadWrite.All", "ChannelMessage.Send", "ChannelMessage.Read.All",
                               "Chat.Create", "Chat.ReadWrite", "ChatMessage.Send", "Presence.ReadWrite", "Presence.Read.All",
                               "TeamsAppInstallation.ReadWriteForTeam", "TeamsAppInstallation.ReadWriteForUser",
                               "Application.ReadWrite.All", "AppRoleAssignment.ReadWrite.All"])
    chat_scopes = ["Chat.ReadWrite", "ChatMessage.Send", "Team.ReadBasic.All", "Channel.ReadBasic.All", "ChannelMessage.Read.All",
                   "ChannelMessage.Send"]
    diego = ctx.user("diego", chat_scopes)
    lynne = ctx.user("lynne", chat_scopes)
    adele = ctx.user("adele", chat_scopes)

    # ------------------------------------------------------------------ create a team (and its Microsoft 365 group)
    created = megan.post("/teams", {"template@odata.bind": f"{GRAPH}/teamsTemplates('standard')", "displayName": f"Launch Squad {ctx.marker}",
                                    "description": "Retail launch war room", "visibility": "private",
                                    "members": [member(megan_id, ["owner"]), member(alex_id)]})
    location, content_location = created.headers.get("location", ""), created.headers.get("content-location", "")
    team_id = created.get("id") or (content_location.split("teams('")[1].split("'")[0] if "teams('" in content_location else None)
    ctx.check("POST /teams -> 202 Accepted, empty body, Location /teams('{id}')/operations('{opId}'), Content-Location /teams('{id}')",
              created.status == 202 and not created.body and team_id
              and re.fullmatch(rf"/teams\('{re.escape(team_id)}'\)/operations\('[^']+'\)", location)
              and content_location == f"/teams('{team_id}')", repr(created) + f" Location={location!r} Content-Location={content_location!r}")
    ctx.expect(megan.get(location or "/teams/none/operations/none"), 200,
               "GET the Location: teamsAsyncOperation createTeam, succeeded, targetResourceId = the team",
               lambda r: r.get("operationType") == "createTeam" and r.get("status") == "succeeded" and r.get("targetResourceId") == team_id
               and r.get("targetResourceLocation") == f"/teams('{team_id}')" and r.get("id") in location)
    team = ctx.expect(megan.get(f"/teams/{team_id}"), 200, "GET the new team: private, not archived, webUrl",
                      lambda r: r.get("displayName") == f"Launch Squad {ctx.marker}" and r.get("isArchived") is False and r.get("webUrl"))
    ctx.expect(megan.get(f"/groups/{team_id}"), 200, "its Microsoft 365 group: Unified, resourceProvisioningOptions [Team]",
               lambda r: r.get("groupTypes") == ["Unified"] and "Team" in r.get("resourceProvisioningOptions", []))
    ctx.expect(megan.get(f"/teams/{team_id}/members"), 200, "team members came from the create request (user@odata.bind): Megan owner, Alex",
               lambda r: user_ids(r.value) == {megan_id, alex_id}
               and any(m.get("userId") == megan_id and "owner" in m.get("roles", []) for m in r.value))
    ctx.check("the team does not keep the create-time bindings (template@odata.bind, members) as properties",
              not any(k.endswith("@odata.bind") or k == "members" for k in team.json or {}), sorted((team.json or {}).keys()))
    general = ctx.expect(megan.get(f"/teams/{team_id}/primaryChannel"), 200, "primaryChannel is General", lambda r: r.get("displayName") == "General")
    ctx.expect(megan.get(f"/teams/{team_id}/channels"), 200, "a new team has exactly the General channel",
               lambda r: [c.get("displayName") for c in r.value] == ["General"])
    ctx.expect(megan.get("/me/joinedTeams"), 200, "Megan's joinedTeams: Sales and Marketing and the new team (@odata.context ...$metadata#teams)",
               lambda r: {SALES_TEAM, team_id} <= ids(r.value) and r.get("@odata.context", "").endswith("/$metadata#teams"))
    ctx.expect(megan.patch(f"/teams/{team_id}", {"memberSettings": {"allowCreateUpdateChannels": False}}), 204,
               "PATCH /teams/{id} (memberSettings) -> 204 No Content")
    ctx.expect(megan.get(f"/teams/{team_id}?$select=memberSettings"), 200, "the setting persisted",
               lambda r: r.get("memberSettings", {}).get("allowCreateUpdateChannels") is False)

    # ------------------------------------------------------------------ team membership
    added = megan.post(f"/teams/{team_id}/members", member(diego_id))
    ctx.check("POST /teams/{id}/members (Diego, user@odata.bind key form) -> 201 aadUserConversationMember",
              added.status == 201 and added.get("userId") == diego_id and added.get("roles") == []
              and added.get("@odata.type") == "#microsoft.graph.aadUserConversationMember", repr(added))
    if added.status != 201:   # keep the scenario going through the group (documented equivalent) so later checks stay meaningful
        megan.post(f"/groups/{team_id}/members/$ref", {"@odata.id": f"{GRAPH}/directoryObjects/{diego_id}"})
    ctx.expect(diego.get("/me/joinedTeams"), 200, "Diego's joinedTeams now has the team", lambda r: team_id in ids(r.value))
    ctx.expect(megan.get(f"/groups/{team_id}/members?$select=id"), 200, "team membership is group membership: Diego is in the group",
               lambda r: diego_id in ids(r.value))
    ctx.expect(ctx.user("diego", ["TeamMember.ReadWrite.All"]).post(f"/teams/{team_id}/members", member(lynne_id)), 403,
               "a member who is not an owner cannot add members, even with TeamMember.ReadWrite.All -> 403",
               lambda r: "owner" in r.error.get("message", ""))
    temp = megan.post(f"/teams/{team_id}/members", {"@odata.type": "#microsoft.graph.aadUserConversationMember", "roles": [],
                                                    "user@odata.bind": f"{GRAPH}/users/{lynne_id}"})
    ctx.check("add Lynne (user@odata.bind path form .../users/{id}) -> 201", temp.status == 201 and temp.get("userId") == lynne_id, repr(temp))
    ctx.expect(lynne.get(f"/teams/{team_id}/channels"), 200, "as a member Lynne lists the team's channels")
    ctx.expect(megan.get(f"/teams/{team_id}/members/{temp.get('id')}"), 200, "GET /teams/{id}/members/{membershipId} -> the member",
               lambda r: r.get("userId") == lynne_id and r.get("email") == "lynne@contoso.com")
    ctx.expect(megan.delete(f"/teams/{team_id}/members/{temp.get('id')}"), 204, "DELETE /teams/{id}/members/{membershipId} -> 204")
    ctx.expect(megan.get(f"/teams/{team_id}/members"), 200, "members: Megan (owner), Alex, Diego; Lynne removed",
               lambda r: user_ids(r.value) == {megan_id, alex_id, diego_id})
    ctx.expect(lynne.get(f"/teams/{team_id}/channels"), 403, "Lynne (not a member) cannot list the team's channels")

    # ------------------------------------------------------------------ channels
    channel = ctx.expect(megan.post(f"/teams/{team_id}/channels", {"displayName": "Store Ops", "description": "Store operations",
                                                                   "membershipType": "standard"}), 201,
                         "create a standard channel -> 201 with id 19:...@thread.tacv2 and webUrl",
                         lambda r: r.get("id", "").startswith("19:") and r.get("webUrl"))
    cid = channel.get("id")
    dup = megan.post(f"/teams/{team_id}/channels", {"displayName": "store ops"})
    ctx.check("duplicate channel name (case-insensitive) is rejected (NameAlreadyExists)", dup.status in (400, 409)
              and dup.error.get("code") == "NameAlreadyExists", repr(dup))
    ctx.expect(megan.patch(f"/teams/{team_id}/channels/{cid}", {"description": "Store operations and signage"}), 204,
               "PATCH channel description -> 204 No Content")
    ctx.expect(diego.get(f"/teams/{team_id}/channels/{cid}"), 200, "member Diego reads the channel with the new description",
               lambda r: r.get("description") == "Store operations and signage")
    ctx.expect(megan.delete(f"/teams/{team_id}/channels/{general.get('id')}"), 400, "the General channel cannot be deleted -> 400")
    scratch = megan.post(f"/teams/{team_id}/channels", {"displayName": "Scratch"})
    ctx.expect(megan.delete(f"/teams/{team_id}/channels/{scratch.get('id')}"), 204, "delete another channel -> 204")
    ctx.expect(megan.get(f"/teams/{team_id}/channels"), 200, "channels: General and Store Ops",
               lambda r: {c.get("displayName") for c in r.value} == {"General", "Store Ops"})

    # ------------------------------------------------------------------ channel messages, replies, mentions, reactions
    msgs = f"/teams/{team_id}/channels/{cid}/messages"
    _, delta_link = megan.delta(f"{msgs}/delta")
    post = ctx.expect(megan.post(msgs, {"body": {"contentType": "html", "content": f'<at id="0">Diego Siciliani</at> please check the signage {ctx.marker}'},
                                        "mentions": [{"id": 0, "mentionText": "Diego Siciliani", "mentioned": {
                                            "user": {"id": diego_id, "displayName": "Diego Siciliani", "userIdentityType": "aadUser"}}}]}),
                      201, "post a channel message with an @mention -> 201 (from Megan, channelIdentity, mentions)",
                      lambda r: r.get("from", {}).get("user", {}).get("id") == megan_id and r.get("messageType") == "message"
                      and r.get("channelIdentity") == {"teamId": team_id, "channelId": cid}
                      and r.get("mentions", [{}])[0].get("mentioned", {}).get("user", {}).get("id") == diego_id)
    mid = post.get("id")
    reply = ctx.expect(diego.post(f"{msgs}/{mid}/replies", {"body": {"contentType": "text", "content": "On it, ordering prints today."}}), 201,
                       "Diego replies -> 201 with replyToId = the root message", lambda r: r.get("replyToId") == mid
                       and r.get("from", {}).get("user", {}).get("id") == diego_id)
    ctx.expect(megan.get(f"{msgs}/{mid}/replies"), 200, "the thread lists the reply", lambda r: ids(r.value) == {reply.get("id")})
    ctx.expect(megan.get(msgs), 200, "the channel's message list holds root posts only", lambda r: mid in ids(r.value) and reply.get("id") not in ids(r.value))
    ctx.expect(megan.get(f"{msgs}/{mid}?$expand=replies"), 200, "$expand=replies inlines the reply",
               lambda r: [x.get("id") for x in r.get("replies", [])] == [reply.get("id")])
    ctx.expect(diego.post(f"{msgs}/{mid}/setReaction", {"reactionType": "like"}), 204, "Diego reacts 'like' -> 204")
    ctx.expect(megan.get(f"{msgs}/{mid}"), 200, "the message carries Diego's reaction (chatMessageReaction with the user identity)",
               lambda r: any(x.get("reactionType") == "like" and x.get("user", {}).get("user", {}).get("id") == diego_id for x in r.get("reactions", [])))
    ctx.expect(diego.post(f"{msgs}/{mid}/unsetReaction", {"reactionType": "like"}), 204, "unsetReaction -> 204")
    ctx.expect(megan.get(f"{msgs}/{mid}"), 200, "the reaction is gone", lambda r: r.get("reactions") == [])
    ctx.expect(megan.patch(f"{msgs}/{mid}", {"body": {"contentType": "html", "content": f"Signage check {ctx.marker} (edited)"}}), 204,
               "the sender edits the message -> 204 No Content")
    ctx.expect(megan.get(f"{msgs}/{mid}"), 200, "the edit is stamped lastEditedDateTime",
               lambda r: "(edited)" in r.get("body", {}).get("content", "") and r.get("lastEditedDateTime"))
    changes, _ = megan.delta(delta_link) if delta_link else (None, None)
    ctx.check("channel messages delta: the next round has the new root post", changes is not None and mid in ids(changes), changes)
    ctx.expect(megan.post(f"{msgs}/{mid}/softDelete", {}), 204, "softDelete -> 204")
    ctx.expect(megan.get(f"{msgs}/{mid}"), 200, "soft-deleted: deletedDateTime set, body emptied", lambda r: r.get("deletedDateTime"))
    ctx.expect(megan.post(f"{msgs}/{mid}/undoSoftDelete", {}), 204, "undoSoftDelete -> 204")
    ctx.expect(megan.get(f"{msgs}/{mid}"), 200, "restored: deletedDateTime cleared", lambda r: r.get("deletedDateTime") is None)
    ctx.expect(lynne.get(f"{msgs}/{mid}"), 403, "non-member Lynne cannot read a channel message -> 403")
    ctx.expect(lynne.post(msgs, {"body": {"content": "hi"}}), 403, "... nor post in the channel -> 403")

    # ------------------------------------------------------------------ app-only archiver: getAllMessages with ChannelMessage.Read.All
    reg = megan.post("/applications", {"displayName": f"e2e teams archiver {ctx.marker}", "signInAudience": "AzureADMyOrg"})
    sp = megan.get(f"/servicePrincipals(appId='{reg.get('appId')}')")
    secret = megan.post(f"/applications/{reg.get('id')}/addPassword", {"passwordCredential": {"displayName": "archiver"}}).get("secretText")
    graph_roles = {r.get("value"): r.get("id") for r in megan.get(f"/servicePrincipals/{GRAPH_SP}?$select=appRoles").get("appRoles", [])}
    for role in ("ChannelMessage.Read.All", "Chat.Read.All"):
        megan.post(f"/servicePrincipals/{sp.get('id')}/appRoleAssignments",
                   {"principalId": sp.get("id"), "resourceId": GRAPH_SP, "appRoleId": graph_roles.get(role)})
    archiver = ctx.app(client=reg.get("appId"), secret=secret)
    ctx.expect(archiver.get(f"/teams/{team_id}/channels/getAllMessages"), 200,
               "app with ChannelMessage.Read.All: channels/getAllMessages returns the posts of every channel of the team",
               lambda r: mid in ids(r.value))
    ctx.expect(ctx.app().get(f"/teams/{team_id}/channels/getAllMessages"), 403, "an app without ChannelMessage.Read.All -> 403")

    # ------------------------------------------------------------------ archive
    archived = ctx.expect(megan.post(f"/teams/{team_id}/archive", {}), 202, "archive the team -> 202 Accepted with a Location (teamsAsyncOperation)",
                          lambda r: re.fullmatch(rf"/teams\('{re.escape(team_id)}'\)/operations\('[^']+'\)", r.headers.get("location", "")))
    ctx.expect(megan.get(archived.headers.get("location") or "/teams/none/operations/none"), 200, "the archive operation: archiveTeam, succeeded",
               lambda r: r.get("operationType") == "archiveTeam" and r.get("status") == "succeeded")
    ctx.expect(megan.get(f"/teams/{team_id}?$select=isArchived"), 200, "isArchived true", lambda r: r.get("isArchived") is True)
    # team-archive documents the read-only state but not the error body; the simulator answers 403 Forbidden.
    ctx.expect(diego.post(msgs, {"body": {"content": "posting into an archived team"}}), (400, 403), "an archived team is read-only: posting is rejected")
    ctx.expect(megan.post(f"/teams/{team_id}/channels", {"displayName": "While archived"}), (400, 403), "... and so is creating a channel")
    ctx.expect(diego.post(f"{msgs}/{mid}/setReaction", {"reactionType": "like"}), (400, 403), "... and reacting to a message")
    ctx.expect(megan.patch(f"/teams/{team_id}", {"description": "renamed while archived"}), (400, 403), "... and editing the team's settings")
    ctx.expect(megan.get(f"{msgs}/{mid}"), 200, "reading stays allowed in an archived team")
    ctx.expect(megan.post(f"/teams/{team_id}/unarchive", {}), 202, "unarchive -> 202")
    ctx.expect(diego.post(msgs, {"body": {"content": f"Back in business {ctx.marker}"}}), 201, "posting works again after unarchive")

    # ------------------------------------------------------------------ chats: 1:1, group chat, members, read state
    one = ctx.expect(megan.post("/chats", {"chatType": "oneOnOne", "members": [member(megan_id, ["owner"]), member(lynne_id, ["owner"])]}), 201,
                     "create a 1:1 chat Megan-Lynne -> 201 (id ...@unq.gbl.spaces)", lambda r: r.get("id", "").endswith("@unq.gbl.spaces"))
    ctx.expect(megan.post("/chats", {"chatType": "oneOnOne", "members": [member(megan_id, ["owner"]), member(lynne_id, ["owner"])]}),
               (200, 201), "creating the same 1:1 chat again returns the existing chat", lambda r: r.get("id") == one.get("id"))
    ctx.expect(megan.post("/chats", {"chatType": "oneOnOne", "members": [member(megan_id), member(lynne_id), member(alex_id)]}), 400,
               "a 1:1 chat with three members -> 400")
    group = ctx.expect(megan.post("/chats", {"chatType": "group", "topic": f"Venue scouting {ctx.marker}",
                                             "members": [member(megan_id, ["owner"]), member(adele_id, ["owner"]), member(diego_id, ["owner"])]}),
                       201, "create a group chat (Megan, Adele, Diego) -> 201 (id ...@thread.v2)",
                       lambda r: r.get("chatType") == "group" and r.get("id", "").endswith("@thread.v2"))
    gchat = group.get("id")
    ctx.expect(megan.get(f"/chats/{gchat}/members"), 200, "chat members are aadUserConversationMembers with displayName/email",
               lambda r: user_ids(r.value) == {megan_id, adele_id, diego_id}
               and all(m.get("@odata.type") == "#microsoft.graph.aadUserConversationMember" and m.get("displayName") for m in r.value))
    first = ctx.expect(megan.post(f"/chats/{gchat}/messages", {"body": {"content": f"Shortlist: Pier 57 and the flagship {ctx.marker}"}}), 201,
                       "Megan posts in the group chat -> 201 with chatId", lambda r: r.get("chatId") == gchat)
    ctx.expect(lynne.get(f"/chats/{gchat}"), 403, "non-member Lynne: GET chat -> 403")
    ctx.expect(lynne.get(f"/chats/{gchat}/messages"), 403, "non-member Lynne: list messages -> 403")
    ctx.expect(lynne.get("/me/chats"), 200, "Lynne's /me/chats lists the 1:1 with Megan but not the group chat (@odata.context ...$metadata#chats)",
               lambda r: one.get("id") in ids(r.value) and gchat not in ids(r.value) and r.get("@odata.context", "").endswith("/$metadata#chats"))
    ctx.expect(lynne.get("/chats"), 200, "GET /chats (delegated) lists only Lynne's chats", lambda r: gchat not in ids(r.value) and one.get("id") in ids(r.value))
    quoted = megan.post(f"/chats/{gchat}/members", dict(member(alex_id, ["owner"]), visibleHistoryStartDateTime="0001-01-01T00:00:00Z"))
    ctx.check("add a chat member with user@odata.bind in key form .../users('{id}') -> 201", quoted.status == 201
              and quoted.get("userId") == alex_id, repr(quoted))
    if quoted.status == 201:
        megan.delete(f"/chats/{gchat}/members/{quoted.get('id')}")
    added_m = ctx.expect(megan.post(f"/chats/{gchat}/members", {
        "@odata.type": "#microsoft.graph.aadUserConversationMember", "user@odata.bind": f"{GRAPH}/users/{lynne_id}",
        "visibleHistoryStartDateTime": "0001-01-01T00:00:00Z", "roles": ["owner"]}),
        201, "add Lynne to the group chat (user@odata.bind .../users/{id}, full history) -> 201", lambda r: r.get("userId") == lynne_id)
    if added_m.status != 201:   # keep the chat scenario meaningful: the member's userId is also accepted by the simulator
        added_m = megan.post(f"/chats/{gchat}/members", {"@odata.type": "#microsoft.graph.aadUserConversationMember", "userId": lynne_id,
                                                         "visibleHistoryStartDateTime": "0001-01-01T00:00:00Z", "roles": ["owner"]})
        ctx.note(f"chat member added via userId instead of user@odata.bind: {added_m.status}")
    ctx.expect(lynne.get(f"/chats/{gchat}/messages"), 200, "Lynne now reads the history", lambda r: first.get("id") in ids(r.value))
    diego_membership = next((m.get("id") for m in megan.get(f"/chats/{gchat}/members").value if m.get("userId") == diego_id), None)
    ctx.expect(megan.delete(f"/chats/{gchat}/members/{diego_membership}"), 204, "remove Diego from the chat -> 204")
    ctx.expect(diego.get(f"/chats/{gchat}/messages"), 403, "Diego lost access -> 403")
    ctx.expect(megan.patch(f"/chats/{gchat}", {"topic": f"Venue scouting {ctx.marker} (final)"}), 200, "rename the group chat topic -> 200",
               lambda r: r.get("topic", "").endswith("(final)"))
    last = lynne.post(f"/chats/{gchat}/messages", {"body": {"content": f"Pier 57 has the better loading dock {ctx.marker}"}})
    ctx.expect(megan.get("/me/chats?$expand=members,lastMessagePreview"), 200,
               "$expand=members,lastMessagePreview: the group chat previews Lynne's latest message",
               lambda r: any(c.get("id") == gchat and c.get("lastMessagePreview", {}).get("id") == last.get("id")
                             and user_ids(c.get("members", [])) == {megan_id, adele_id, lynne_id} for c in r.value))
    ctx.expect(megan.post(f"/chats/{gchat}/messages/{last.get('id')}/setReaction", {"reactionType": "heart"}), 204, "Megan hearts it -> 204")
    ctx.expect(lynne.get(f"/chats/{gchat}/messages/{last.get('id')}"), 200, "Lynne sees Megan's heart",
               lambda r: any(x.get("reactionType") == "heart" and x.get("user", {}).get("user", {}).get("id") == megan_id for x in r.get("reactions", [])))
    me_user = {"user": {"id": megan_id, "tenantId": TENANT}}
    ctx.expect(megan.post(f"/chats/{gchat}/markChatUnreadForUser", dict(me_user, lastMessageReadDateTime="2020-01-01T00:00:00Z")), 204,
               "markChatUnreadForUser -> 204")
    ctx.expect(megan.get(f"/chats/{gchat}"), 200, "viewpoint.lastMessageReadDateTime moved back",
               lambda r: r.get("viewpoint", {}).get("lastMessageReadDateTime", "").startswith("2020-01-01"))
    ctx.expect(megan.post(f"/chats/{gchat}/markChatReadForUser", me_user), 204, "markChatReadForUser -> 204")
    ctx.expect(megan.get(f"/chats/{gchat}"), 200, "viewpoint is read up to now (after the last message)",
               lambda r: r.get("viewpoint", {}).get("lastMessageReadDateTime", "") >= last.get("createdDateTime", "~"))
    ctx.expect(megan.post(f"/chats/{gchat}/markChatReadForUser", {"user": {"id": lynne_id, "tenantId": TENANT}}), 403,
               "a delegated caller cannot mark the chat read for someone else -> 403")
    ctx.expect(megan.post(f"/chats/{gchat}/hideForUser", me_user), 204, "hideForUser -> 204")
    ctx.expect(megan.get(f"/chats/{gchat}"), 200, "viewpoint.isHidden true for Megan", lambda r: r.get("viewpoint", {}).get("isHidden") is True)
    ctx.expect(lynne.get(f"/chats/{gchat}"), 200, "but not for Lynne", lambda r: r.get("viewpoint", {}).get("isHidden") is False)
    ctx.expect(megan.post(f"/chats/{gchat}/unhideForUser", me_user), 204, "unhideForUser -> 204")
    ctx.expect(archiver.get(f"/chats/{gchat}/messages"), 200, "app with Chat.Read.All reads any chat's messages",
               lambda r: last.get("id") in ids(r.value))

    # ------------------------------------------------------------------ the Adele persona agent
    one_adele = megan.post("/chats", {"chatType": "oneOnOne", "members": [member(megan_id, ["owner"]), member(adele_id, ["owner"])]})
    adele_chat = one_adele.get("id")
    ask = megan.post(f"/chats/{adele_chat}/messages", {"body": {"content": f"Can you send me the store list by Monday? ({ctx.marker})"}})
    ctx.check("Megan writes Adele 1:1 (the seeded chat, reused)", ask.status == 201 and ask.get("chatId") == adele_chat, repr(ask))
    answered = poll(lambda: megan.get(f"/chats/{adele_chat}/messages?$top=50").value, lambda v: any(
        m.get("from", {}).get("user", {}).get("id") == adele_id and "Thanks Megan" in m.get("body", {}).get("content", "")
        and ctx.marker in m.get("body", {}).get("content", "") for m in v))
    ctx.check("Adele's persona agent answers 'Thanks Megan ...' quoting the message", any(
        m.get("from", {}).get("user", {}).get("id") == adele_id and "Thanks Megan" in m.get("body", {}).get("content", "")
        and ctx.marker in m.get("body", {}).get("content", "") for m in answered or []), (answered or [])[:3])
    quiet = megan.post(f"/chats/{gchat}/messages", {"body": {"content": f"Group FYI without a mention {ctx.marker}-q"}})
    time.sleep(1.0)
    ctx.check("in a group chat Adele stays quiet unless @mentioned", quiet.status == 201 and not any(
        m.get("from", {}).get("user", {}).get("id") == adele_id for m in megan.get(f"/chats/{gchat}/messages?$top=50").value), quiet)
    megan.post(f"/chats/{gchat}/messages", {"body": {"contentType": "html", "content": f'<at id="0">Adele Vance</at> can you confirm Pier 57? {ctx.marker}-m'},
                                            "mentions": [{"id": 0, "mentionText": "Adele Vance", "mentioned": {"user": {
                                                "id": adele_id, "displayName": "Adele Vance", "userIdentityType": "aadUser"}}}]})
    mentioned = poll(lambda: megan.get(f"/chats/{gchat}/messages?$top=50").value,
                     lambda v: any(m.get("from", {}).get("user", {}).get("id") == adele_id for m in v))
    ctx.check("@mentioned in the group chat, Adele answers there", any(m.get("from", {}).get("user", {}).get("id") == adele_id
                                                                       and "Thanks Megan" in m.get("body", {}).get("content", "") for m in mentioned or []))

    # ------------------------------------------------------------------ presence
    ctx.expect(megan.get("/me/presence"), 200, "presence: Available by default", lambda r: r.get("availability") == "Available")
    session = {"sessionId": PUBLIC_CLIENT, "availability": "Busy", "activity": "InACall", "expirationDuration": "PT1H"}
    ctx.expect(megan.post(f"/users/{megan_id}/presence/setPresence", session), 200, "setPresence (app session) Busy/InACall -> 200")
    ctx.expect(megan.get("/me/presence"), 200, "presence is Busy/InACall", lambda r: (r.get("availability"), r.get("activity")) == ("Busy", "InACall"))
    ctx.expect(megan.post(f"/users/{megan_id}/presence/setUserPreferredPresence",
                          {"availability": "DoNotDisturb", "activity": "DoNotDisturb", "expirationDuration": "PT8H"}), 200,
               "setUserPreferredPresence DoNotDisturb -> 200")
    ctx.expect(megan.get("/me/presence"), 200, "the preferred presence wins over the session", lambda r: r.get("availability") == "DoNotDisturb")
    ctx.expect(megan.post(f"/users/{megan_id}/presence/clearUserPreferredPresence", {}), 200, "clearUserPreferredPresence -> 200")
    ctx.expect(megan.get("/me/presence"), 200, "back to the session's Busy", lambda r: r.get("availability") == "Busy")
    ctx.expect(megan.post(f"/users/{megan_id}/presence/setStatusMessage",
                          {"statusMessage": {"message": {"content": "At the Seattle venue", "contentType": "text"}}}), 200, "setStatusMessage -> 200")
    ctx.expect(megan.post("/communications/getPresencesByUserId", {"ids": [megan_id, adele_id]}), 200,
               "getPresencesByUserId: Megan Busy with her status message, Adele Available",
               lambda r: {(p.get("id"), p.get("availability")) for p in r.value} == {(megan_id, "Busy"), (adele_id, "Available")}
               and any(p.get("statusMessage", {}).get("message", {}).get("content") == "At the Seattle venue" for p in r.value))
    ctx.expect(megan.post(f"/users/{megan_id}/presence/clearPresence", {"sessionId": PUBLIC_CLIENT}), 200, "clearPresence -> 200")
    ctx.expect(megan.get("/me/presence"), 200, "presence Available again", lambda r: r.get("availability") == "Available")
    ctx.expect(megan.post(f"/users/{megan_id}/presence/setPresence", {"availability": "Busy"}), 400, "setPresence without sessionId/activity -> 400")
    narrow = fresh_api(ctx, megan, "presence-read", "alex", ["Presence.Read"])
    ctx.expect(narrow.get("/me/presence"), 200, "Presence.Read: own presence")
    ctx.expect(narrow.get(f"/users/{megan_id}/presence"), 403, "Presence.Read: someone else's presence needs Presence.Read.All -> 403")

    # ------------------------------------------------------------------ installed apps (read-only: no bot runs in this suite)
    ctx.expect(megan.get(f"/teams/{SALES_TEAM}/installedApps?$expand=teamsAppDefinition"), 200,
               "Sales and Marketing has Echo Bot installed (teamsAppDefinition with its bot)",
               lambda r: any(a.get("teamsApp", {}).get("id") == ECHO_APP and a.get("teamsAppDefinition", {}).get("bot") for a in r.value))
    personal = megan.get("/me/teamwork/installedApps?$expand=teamsApp")
    ctx.expect(personal, 200, "Megan has Echo Bot in personal scope", lambda r: any(a.get("teamsApp", {}).get("displayName") == "Echo Bot" for a in r.value))
    inst = next((a for a in personal.value if a.get("teamsApp", {}).get("id") == ECHO_APP), {})
    ctx.expect(megan.get(f"/me/teamwork/installedApps/{inst.get('id')}/chat"), 200, "the personal installation's chat with the bot (oneOnOne)",
               lambda r: r.get("chatType") == "oneOnOne")
    ctx.expect(megan.post(f"/teams/{SALES_TEAM}/installedApps", {"teamsApp@odata.bind": f"{GRAPH}/appCatalogs/teamsApps/{ECHO_APP}"}), 409,
               "installing Echo Bot twice in the same team -> 409")
    ctx.expect(megan.post(f"/teams/{team_id}/installedApps", {"teamsApp@odata.bind": f"{GRAPH}/appCatalogs/teamsApps/00000000-0000-0000-0000-00000000beef"}),
               404, "installing an app that is not in the catalog -> 404")
    ctx.expect(lynne.get(f"/teams/{SALES_TEAM}/installedApps"), 403, "non-member Lynne cannot list a team's apps")

    # ------------------------------------------------------------------ team-enable an existing Microsoft 365 group
    grp = megan.post("/groups", {"displayName": f"E2E Teamify {ctx.marker}", "groupTypes": ["Unified"], "mailEnabled": True,
                                 "mailNickname": f"e2eteamify{ctx.marker}", "securityEnabled": False,
                                 "members@odata.bind": [f"{GRAPH}/users/{alex_id}"]})
    from_group = megan.post("/teams", {"template@odata.bind": f"{GRAPH}/teamsTemplates('standard')",
                                       "group@odata.bind": f"{GRAPH}/groups('{grp.get('id')}')"})
    joined = ctx.user("alex", ["Team.ReadBasic.All"]).get("/me/joinedTeams")
    teamified = megan.get(f"/teams/{grp.get('id')}")
    ctx.check("POST /teams with group@odata.bind team-enables that group (202, same id and displayName) and its member Alex sees it in joinedTeams",
              from_group.status == 202 and teamified.status == 200 and teamified.get("displayName") == f"E2E Teamify {ctx.marker}"
              and from_group.headers.get("content-location") == f"/teams('{grp.get('id')}')" and grp.get("id") in ids(joined.value),
              repr(from_group) + " " + repr(teamified))
    ctx.expect(megan.get(f"/teams/{grp.get('id')}/members"), 200, "the team's members are the group's: Megan (owner) and Alex",
               lambda r: user_ids(r.value) == {megan_id, alex_id}
               and any(m.get("userId") == megan_id and "owner" in m.get("roles", []) for m in r.value))
    ctx.expect(megan.post("/teams", {"group@odata.bind": f"{GRAPH}/groups('{grp.get('id')}')", "displayName": "Other name"}), 400,
               "group@odata.bind together with displayName -> 400 (the team inherits it from the group)")
    megan.delete(f"/groups/{grp.get('id')}")
    if from_group.get("id") and from_group.get("id") != grp.get("id"):
        megan.delete(f"/groups/{from_group.get('id')}")

    # ------------------------------------------------------------------ deleting the group deletes the team
    ctx.expect(megan.delete(f"/groups/{team_id}"), 204, "delete the team's Microsoft 365 group -> 204")
    ctx.expect(megan.get(f"/teams/{team_id}"), 404, "the team is gone with it -> 404")
    ctx.expect(diego.get("/me/joinedTeams"), 200, "and it left Diego's joinedTeams", lambda r: team_id not in ids(r.value))
