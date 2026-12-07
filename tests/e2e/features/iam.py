"""Identity and access management for the two scenario personas: Microsoft Entra directory roles through Microsoft
Graph (RBAC API roleDefinitions/roleAssignments with $filter/$expand, create/delete authorization, legacy directoryRoles
and their members, directoryRoleTemplates, memberOf/transitiveMemberOf with directoryRole objects and OData casts, the
`wids` token claim), Azure RBAC on the production subscription (role assignments, Permissions - List, what a
Contributor may and may not do) and the IT Helpdesk team in Teams.

Personas (packs/seed.yaml, packs/azure.yaml):
  * Adele Vance - end user: no Entra directory role, no Azure role at subscription scope.
  * Lee Gu - IT admin & Power Platform developer: Power Platform Administrator (not Global Administrator) and Azure
    Contributor on the production subscription (enough for a pay-as-you-go billing policy, not for role assignments).
  * Megan Bowen - Global Administrator.
Expectations follow learn.microsoft.com: rbacapplication-list-roledefinitions, rbacapplication-list-roleassignments,
rbacapplication-post-roleassignments, entra/identity/role-based-access-control/manage-roles-portal (404 for an unknown
principal or role definition), directoryrole-list(-members), directoryrole-post-members, user-list-memberof (limited
information for inaccessible member objects), entra permissions-reference, Power Platform pay-as-you-go setup (Owner
or Contributor on the subscription), rest/api/authorization (role assignments, permissions).
"""
import urllib.parse
import uuid

from harness import GRAPH, PUBLIC_CLIENT, SUBSCRIPTION, USERS, Api, jwt_claims

NAME = "iam"
TITLE = "IAM: Entra directory roles (RBAC API, directoryRoles, memberOf, wids), Azure RBAC, IT Helpdesk team"

ARM = "https://management.azure.com"
AUTH_API = "?api-version=2022-04-01"
RG_API = "?api-version=2021-04-01"
DEV_SUBSCRIPTION = "1a2b3c4d-5e6f-7a8b-9c0d-e1f2a3b4c5d6"
CONTRIBUTOR = "b24988ac-6180-42a0-ab88-20f7382dd24c"

GLOBAL_ADMIN = "62e90394-69f5-4237-9190-012177145e10"
GLOBAL_READER = "f2ef992c-3afb-46b9-b7cf-a126ee74c451"
POWER_PLATFORM_ADMIN = "11648597-926c-4cf3-9c36-bcebb0ba8dcc"
DYNAMICS_ADMIN = "44367163-eba1-44c3-98af-f5787879f96a"
USER_ADMIN = "fe930be7-5e62-47db-91af-98c3a49a38b1"
APPLICATION_ADMIN = "9b895d92-2cd3-44c7-9d02-a6ac2d5ea5c3"
CLOUD_APPLICATION_ADMIN = "158c047a-c907-4556-b7ef-446551a6b5f7"
TEAMS_ADMIN = "69091246-20e8-4a56-aa4d-066075b2a7a8"
PRIVILEGED_ROLE_ADMIN = "e8611ab8-c189-46e8-94e1-60213ab1f814"
DEFAULT_USER_ROLE = "b79fbf4d-3ef9-4689-8143-76b194e85509"
BUILT_IN = {GLOBAL_ADMIN: "Global Administrator", GLOBAL_READER: "Global Reader", POWER_PLATFORM_ADMIN: "Power Platform Administrator",
            DYNAMICS_ADMIN: "Dynamics 365 Administrator", USER_ADMIN: "User Administrator", APPLICATION_ADMIN: "Application Administrator",
            CLOUD_APPLICATION_ADMIN: "Cloud Application Administrator", TEAMS_ADMIN: "Teams Administrator",
            PRIVILEGED_ROLE_ADMIN: "Privileged Role Administrator"}

HELPDESK_TEAM = "a5c3e1f7-2b4d-4c6e-8f0a-9b1d3e5f7a2c"
SUPPORT_CHANNEL = "19:8f2c6a1e4b7d4e9a9c3b5d7f1e2a4c6b@thread.tacv2"

RA = "/roleManagement/directory/roleAssignments"
RD = "/roleManagement/directory/roleDefinitions"


def ids(items):
    return {x.get("id") for x in items}


def q(text):
    return urllib.parse.quote(text, safe="'=(),$ ")


def fresh_client(ctx, admin, label):
    """A public client nobody has consented to yet (Entra v2 tokens carry every scope already consented per client)."""
    created = admin.post("/applications", {"displayName": f"e2e iam {label} {ctx.marker}", "isFallbackPublicClient": True,
                                           "publicClient": {"redirectUris": ["http://localhost"]}})
    return created.get("appId")


def narrow(ctx, client_id, user, scopes):
    """A delegated Graph client whose token carries exactly `scopes` (fresh client)."""
    response = ctx.token_request({"client_id": client_id, "grant_type": "password", "username": USERS[user][1], "password": ctx.password,
                                  "scope": " ".join(f"https://graph.microsoft.com/{s}" for s in scopes)})
    return Api(ctx, (response.json or {}).get("access_token")), response


def wids_of(ctx, user):
    response = ctx.token_request({"client_id": PUBLIC_CLIENT, "grant_type": "password", "username": USERS[user][1],
                                  "password": ctx.password, "scope": "https://graph.microsoft.com/User.Read"})
    return jwt_claims((response.json or {}).get("access_token", "")).get("wids")


def check_wids(ctx, user, name, predicate):
    wids = wids_of(ctx, user)
    if wids is None:
        ctx.gap(f"token has no `wids` claim yet (EntraProtocolHandler): {name} not verified")
        return
    ctx.check(name, predicate(wids), wids)


def run(ctx):
    megan_id, adele_id, alex_id, diego_id, lee_id = (USERS[u][0] for u in ("megan", "adele", "alex", "diego", "lee"))
    megan = ctx.user("megan", ["User.Read", "Directory.Read.All", "RoleManagement.ReadWrite.Directory", "Application.ReadWrite.All",
                               "Team.ReadBasic.All", "Channel.ReadBasic.All", "TeamMember.Read.All", "Group.Read.All"])
    lee = ctx.user("lee", ["User.Read", "Directory.Read.All", "RoleManagement.ReadWrite.Directory", "Mail.Read", "Files.Read",
                           "Team.ReadBasic.All", "Channel.ReadBasic.All", "ChannelMessage.Read.All", "Chat.Read"])
    adele = ctx.user("adele", ["User.Read", "RoleManagement.ReadWrite.Directory", "Team.ReadBasic.All", "Channel.ReadBasic.All",
                               "ChannelMessage.Send", "ChannelMessage.Read.All"])

    # ------------------------------------------------------------------ Lee Gu: a real persona
    c = lee.claims
    ctx.check("Lee signs in with ROPC (seeded password): oid, upn leeg@contoso.com", c.get("oid") == lee_id and
              (c.get("upn") or c.get("preferred_username")) == "leeg@contoso.com", {k: c.get(k) for k in ("oid", "upn", "preferred_username")})
    ctx.expect(lee.get("/me?$select=displayName,jobTitle,department,userPrincipalName,mail"), 200,
               "Lee's profile: IT Admin & Power Platform Developer in IT",
               lambda r: r.get("displayName") == "Lee Gu" and r.get("jobTitle") == "IT Admin & Power Platform Developer"
               and r.get("department") == "IT" and r.get("mail") == "leeg@contoso.com")
    ctx.expect(lee.get("/me/mailFolders?$select=displayName"), 200, "Lee has a provisioned mailbox (Inbox, Sent Items)",
               lambda r: {"Inbox", "Sent Items"} <= {f.get("displayName") for f in r.value})
    ctx.expect(lee.get("/me/drive"), 200, "Lee has a OneDrive (business drive owned by him)",
               lambda r: r.get("driveType") == "business" and (r.get("owner") or {}).get("user", {}).get("id") == lee_id)

    # ------------------------------------------------------------------ wids (token claim, from the RBAC store)
    check_wids(ctx, "lee", "Lee's token `wids`: member user role + Power Platform Administrator, not Global Administrator",
               lambda w: POWER_PLATFORM_ADMIN in w and GLOBAL_ADMIN not in w and DEFAULT_USER_ROLE in w)
    check_wids(ctx, "megan", "Megan's token `wids` includes Global Administrator", lambda w: GLOBAL_ADMIN in w)
    check_wids(ctx, "adele", "Adele's token `wids`: only the implicit member user role", lambda w: set(w) <= {DEFAULT_USER_ROLE})

    # ------------------------------------------------------------------ roleDefinitions
    defs = megan.get(RD)
    by_id = {d.get("id"): d for d in defs.value}
    ctx.expect(defs, 200, "roleDefinitions: the built-in roles with documented ids, displayName, isBuiltIn, templateId == id",
               lambda r: all(by_id.get(t, {}).get("displayName") == n and by_id[t].get("isBuiltIn") is True
                             and by_id[t].get("templateId") == t for t, n in BUILT_IN.items())
               and r.get("@odata.context", "").endswith("$metadata#roleManagement/directory/roleDefinitions"))
    ppa = by_id.get(POWER_PLATFORM_ADMIN, {})
    actions = (ppa.get("rolePermissions") or [{}])[0].get("allowedResourceActions", [])
    ctx.check("Power Platform Administrator rolePermissions: Power Apps, Power Automate, Dynamics 365 - nothing in microsoft.directory",
              {"microsoft.powerApps/allEntities/allTasks", "microsoft.flow/allEntities/allTasks", "microsoft.dynamics365/allEntities/allTasks"}
              <= set(actions) and not any(a.startswith("microsoft.directory/") for a in actions), actions)
    pra = (by_id.get(PRIVILEGED_ROLE_ADMIN, {}).get("rolePermissions") or [{}])[0].get("allowedResourceActions", [])
    ctx.check("Privileged Role Administrator may manage role assignments (microsoft.directory/roleAssignments/allProperties/allTasks)",
              "microsoft.directory/roleAssignments/allProperties/allTasks" in pra, pra[:10])
    ga = (by_id.get(GLOBAL_ADMIN, {}).get("rolePermissions") or [{}])[0].get("allowedResourceActions", [])
    ctx.check("Global Administrator's permission set is a superset of Power Platform Administrator's", set(actions) <= set(ga) and len(ga) > 100,
              len(ga))
    gr = (by_id.get(GLOBAL_READER, {}).get("rolePermissions") or [{}])[0].get("allowedResourceActions", [])
    ctx.check("Global Reader holds no directory write action", gr and not any(a.startswith("microsoft.directory/") and
                                                                              a.rsplit("/", 1)[-1] in ("update", "create", "delete", "allTasks")
                                                                              for a in gr), gr[:10])
    ctx.expect(megan.get(f"{RD}?$filter=" + q("displayName eq 'Power Platform Administrator'")), 200,
               "$filter displayName eq 'Power Platform Administrator' -> that role only", lambda r: ids(r.value) == {POWER_PLATFORM_ADMIN})
    ctx.expect(megan.get(f"{RD}?$filter=isBuiltIn eq true&$select=id,displayName"), 200, "$filter isBuiltIn eq true + $select",
               lambda r: set(BUILT_IN) <= ids(r.value) and all(set(k for k in d if not k.startswith("@")) <= {"id", "displayName"} for d in r.value))
    ctx.expect(megan.get(f"{RD}/{POWER_PLATFORM_ADMIN}"), 200, "GET roleDefinitions/{id}: unifiedRoleDefinition entity",
               lambda r: r.get("displayName") == "Power Platform Administrator" and r.get("@odata.context", "").endswith("roleDefinitions/$entity"))
    ctx.expect(megan.get(f"{RD}/00000000-0000-0000-0000-0000000000aa"), 404, "unknown role definition -> 404 Request_ResourceNotFound",
               lambda r: r.error.get("code") == "Request_ResourceNotFound")
    ctx.expect(megan.get("/directoryRoleTemplates?$select=id,displayName"), 200, "directoryRoleTemplates: one per built-in role",
               lambda r: set(BUILT_IN) <= ids(r.value))

    # ------------------------------------------------------------------ roleAssignments: reads
    ctx.expect(megan.get(f"{RA}?$filter=" + q(f"principalId eq '{lee_id}'")), 200,
               "roleAssignments $filter principalId eq Lee -> exactly Power Platform Administrator, tenant-wide",
               lambda r: [(a.get("roleDefinitionId"), a.get("directoryScopeId")) for a in r.value] == [(POWER_PLATFORM_ADMIN, "/")])
    ctx.expect(megan.get(f"{RA}?$filter=" + q(f"roleDefinitionId eq '{GLOBAL_ADMIN}'") + "&$expand=principal"), 200,
               "roleAssignments $filter roleDefinitionId eq Global Administrator&$expand=principal -> Megan (#microsoft.graph.user)",
               lambda r: [((a.get("principal") or {}).get("id"), (a.get("principal") or {}).get("@odata.type")) for a in r.value]
               == [(megan_id, "#microsoft.graph.user")] and not any(k.startswith("_") for k in r.value[0]["principal"]))
    lee_ra = megan.get(f"{RA}?$filter=" + q(f"principalId eq '{lee_id}'") + "&$expand=principal,roleDefinition")
    ctx.expect(lee_ra, 200, "$expand=principal,roleDefinition: Lee Gu + the Power Platform Administrator definition",
               lambda r: r.value[0]["principal"]["displayName"] == "Lee Gu" and r.value[0]["roleDefinition"]["displayName"] == "Power Platform Administrator")
    ctx.expect(megan.get(f"{RA}?$filter=" + q(f"principalId eq '{adele_id}'")), 200, "Adele holds no directory role assignment",
               lambda r: r.value == [])
    lee_ra_id = (lee_ra.value or [{}])[0].get("id", "missing")
    ctx.expect(megan.get(f"{RA}?$filter=" + q(f"principalId eq '{lee_id}' and roleDefinitionId eq '{POWER_PLATFORM_ADMIN}'")
                         + "&$select=principalId,roleDefinitionId&$expand=principal($select=displayName)"), 200,
               "$filter principalId and roleDefinitionId + $select + $expand=principal($select=displayName)",
               lambda r: len(r.value) == 1 and set(k for k in r.value[0] if not k.startswith("@")) == {"id", "principalId", "roleDefinitionId", "principal"}
               and r.value[0]["principal"].get("displayName") == "Lee Gu" and "jobTitle" not in r.value[0]["principal"])
    ctx.expect(megan.get(f"{RA}/{lee_ra_id}"), 200, "GET roleAssignments/{id}",
               lambda r: r.get("principalId") == lee_id and r.get("@odata.context", "").endswith("roleAssignments/$entity"))
    ctx.expect(adele.get(f"{RA}?$filter=" + q(f"principalId eq '{adele_id}'")), 200,
               "a member user may read role assignments (default user permissions)", lambda r: r.value == [])

    # ------------------------------------------------------------------ roleAssignments: who may assign roles
    body = {"@odata.type": "#microsoft.graph.unifiedRoleAssignment", "roleDefinitionId": GLOBAL_ADMIN, "principalId": adele_id, "directoryScopeId": "/"}
    ctx.expect(adele.post(RA, body), 403, "Adele (RoleManagement.ReadWrite.Directory consented, no admin role) cannot assign roles -> 403",
               lambda r: r.error.get("code") == "Authorization_RequestDenied")
    ctx.expect(lee.post(RA, dict(body, principalId=lee_id)), 403,
               "Lee (Power Platform Administrator) cannot assign Global Administrator to himself -> 403 (least privilege)",
               lambda r: r.error.get("code") == "Authorization_RequestDenied")
    ctx.expect(megan.get(f"{RA}?$filter=" + q(f"roleDefinitionId eq '{GLOBAL_ADMIN}'")), 200, "...and nothing was assigned",
               lambda r: {a.get("principalId") for a in r.value} == {megan_id})
    client = fresh_client(ctx, megan, "dirwrite")
    dir_only, _ = narrow(ctx, client, "megan", ["Directory.ReadWrite.All"])
    ctx.expect(dir_only.post(RA, dict(body, principalId=alex_id, roleDefinitionId=GLOBAL_READER)), 403,
               "Global Administrator without RoleManagement.ReadWrite.Directory (Directory.ReadWrite.All only) -> 403")
    reader_client = fresh_client(ctx, megan, "userread")
    user_read, _ = narrow(ctx, reader_client, "megan", ["User.Read"])
    ctx.expect(user_read.get(RA), 403, "User.Read only: listing role assignments -> 403 Authorization_RequestDenied",
               lambda r: r.error.get("code") == "Authorization_RequestDenied")
    ctx.expect(user_read.get("/directoryRoles"), 403, "User.Read only: listing directoryRoles -> 403")
    rm_read, _ = narrow(ctx, reader_client, "adele", ["RoleManagement.Read.Directory"])
    ctx.expect(rm_read.get(f"{RD}?$select=id"), 200, "RoleManagement.Read.Directory (least privileged) reads role definitions")
    ctx.expect(rm_read.post(RA, dict(body, principalId=alex_id)), 403, "RoleManagement.Read.Directory cannot create assignments")

    created = ctx.expect(megan.post(RA, dict(body, principalId=alex_id, roleDefinitionId=GLOBAL_READER)), 201,
                         "Megan (Global Administrator) assigns Global Reader to Alex -> 201 unifiedRoleAssignment",
                         lambda r: r.get("principalId") == alex_id and r.get("roleDefinitionId") == GLOBAL_READER
                         and r.get("directoryScopeId") == "/" and str(r.get("id", "")).endswith("-1")
                         and r.get("@odata.context", "").endswith("roleAssignments/$entity"))
    alex_ra = created.get("id") or "missing"
    ctx.expect(megan.post(RA, dict(body, principalId=alex_id, roleDefinitionId=GLOBAL_READER)), 409,
               "the same principal/role/scope again -> 409 (conflicting object)", lambda r: "conflicting object" in r.error.get("message", ""))
    ctx.expect(megan.post(RA, dict(body, principalId="00000000-0000-0000-0000-0000000000bb")), 404,
               "unknown principal -> 404 Request_ResourceNotFound (manage-roles-portal)", lambda r: r.error.get("code") == "Request_ResourceNotFound")
    ctx.expect(megan.post(RA, dict(body, principalId=alex_id, roleDefinitionId="00000000-0000-0000-0000-0000000000cc")), 404,
               "unknown role definition -> 404 Request_ResourceNotFound", lambda r: r.error.get("code") == "Request_ResourceNotFound")
    ctx.expect(megan.post(RA, {"roleDefinitionId": USER_ADMIN, "principalId": alex_id}), 400,
               "neither directoryScopeId nor appScopeId -> 400 Request_BadRequest", lambda r: r.error.get("code") == "Request_BadRequest")
    ctx.expect(megan.patch(f"{RA}/{alex_ra}", {"directoryScopeId": "/"}), 405, "role assignments cannot be updated (405)")
    ctx.expect(megan.get(f"/users/{alex_id}/memberOf"), 200, "Alex's memberOf now lists the Global Reader directoryRole",
               lambda r: any(x.get("@odata.type") == "#microsoft.graph.directoryRole" and x.get("roleTemplateId") == GLOBAL_READER for x in r.value))
    roles = megan.get("/directoryRoles")
    reader_role = next((x for x in roles.value if x.get("roleTemplateId") == GLOBAL_READER), {})
    ctx.check("the assignment activated the legacy Global Reader directoryRole", bool(reader_role.get("id")), roles)
    ctx.expect(megan.get(f"/directoryRoles/{reader_role.get('id', 'missing')}/members?$select=id,displayName"), 200,
               "Global Reader directoryRole members: Alex", lambda r: ids(r.value) == {alex_id})
    check_wids(ctx, "alex", "Alex's next token `wids` includes Global Reader", lambda w: GLOBAL_READER in w)
    ctx.expect(adele.delete(f"{RA}/{alex_ra}"), 403, "Adele cannot delete a role assignment -> 403")
    ctx.expect(megan.delete(f"{RA}/{alex_ra}"), 204, "Megan deletes the assignment -> 204")
    ctx.expect(megan.get(f"{RA}/{alex_ra}"), 404, "deleted assignment -> 404")
    ctx.expect(megan.get(f"/users/{alex_id}/memberOf"), 200, "Alex's memberOf no longer lists a directoryRole",
               lambda r: not any(x.get("@odata.type") == "#microsoft.graph.directoryRole" for x in r.value))
    check_wids(ctx, "alex", "Alex's next token `wids` no longer includes Global Reader", lambda w: GLOBAL_READER not in w)

    # ------------------------------------------------------------------ legacy directoryRoles
    ctx.expect(megan.get("/directoryRoles"), 200, "directoryRoles: activated Global Administrator and Power Platform Administrator, "
               "object ids differ from template ids, with displayName/description",
               lambda r: {GLOBAL_ADMIN, POWER_PLATFORM_ADMIN} <= {x.get("roleTemplateId") for x in r.value}
               and all(x.get("id") != x.get("roleTemplateId") and x.get("displayName") and x.get("description") for x in r.value)
               and r.get("@odata.context", "").endswith("$metadata#directoryRoles"))
    by_template = {x.get("roleTemplateId"): x for x in megan.get("/directoryRoles").value}
    ga_role, ppa_role = by_template.get(GLOBAL_ADMIN, {}).get("id", "missing"), by_template.get(POWER_PLATFORM_ADMIN, {}).get("id", "missing")
    ctx.expect(megan.get(f"/directoryRoles/{ga_role}/members"), 200, "Global Administrator members: Megan only (#microsoft.graph.user)",
               lambda r: ids(r.value) == {megan_id} and r.value[0].get("@odata.type") == "#microsoft.graph.user")
    ctx.expect(megan.get(f"/directoryRoles/{ppa_role}/members?$select=id,displayName"), 200, "Power Platform Administrator members: Lee only",
               lambda r: ids(r.value) == {lee_id})
    ctx.expect(megan.get(f"/directoryRoles/roleTemplateId={POWER_PLATFORM_ADMIN}/members"), 200,
               "/directoryRoles/roleTemplateId={id}/members (documented segment form) -> Lee", lambda r: ids(r.value) == {lee_id})
    ctx.expect(megan.get(f"/directoryRoles(roleTemplateId='{POWER_PLATFORM_ADMIN}')/members"), 200,
               "/directoryRoles(roleTemplateId='{id}')/members -> Lee", lambda r: ids(r.value) == {lee_id})
    ctx.expect(megan.get(f"/directoryRoles(roleTemplateId='{POWER_PLATFORM_ADMIN}')"), 200,
               "/directoryRoles(roleTemplateId='{id}') -> the directoryRole entity (alternate key)",
               lambda r: r.get("id") == ppa_role and r.get("roleTemplateId") == POWER_PLATFORM_ADMIN and "value" not in (r.json or {}))
    ctx.expect(megan.get(f"/directoryRoles(roleTemplateId='{uuid.uuid4()}')"), 404,
               "/directoryRoles(roleTemplateId='{unknown}') -> 404 Request_ResourceNotFound", lambda r: r.error.get("code") == "Request_ResourceNotFound")
    ctx.expect(adele.post("/directoryRoles", {"roleTemplateId": TEAMS_ADMIN}), 403, "Adele cannot activate a directory role -> 403")
    activated = ctx.expect(megan.post("/directoryRoles", {"roleTemplateId": TEAMS_ADMIN}), 201,
                           "Megan activates Teams Administrator (POST /directoryRoles {roleTemplateId}) -> 201",
                           lambda r: r.get("roleTemplateId") == TEAMS_ADMIN and r.get("displayName") == "Teams Administrator" and r.get("id") != TEAMS_ADMIN)
    ctx.expect(megan.post("/directoryRoles", {"roleTemplateId": TEAMS_ADMIN}), 409, "activating it again -> 409 conflicting object")
    teams_role = activated.get("id") or "missing"
    ref = {"@odata.id": f"{GRAPH}/directoryObjects/{diego_id}"}
    ctx.expect(adele.post(f"/directoryRoles/{teams_role}/members/$ref", ref), 403, "Adele cannot add directory role members -> 403")
    ctx.expect(megan.post(f"/directoryRoles/{teams_role}/members/$ref", ref), 204, "Megan adds Diego to Teams Administrator (members/$ref) -> 204")
    ctx.expect(megan.post(f"/directoryRoles/{teams_role}/members/$ref", ref), 400, "adding him again -> 400 'already exist'",
               lambda r: "already exist" in r.error.get("message", ""))
    ctx.expect(megan.get(f"{RA}?$filter=" + q(f"principalId eq '{diego_id}'")), 200,
               "the legacy $ref created a tenant-wide unifiedRoleAssignment (one store behind both APIs)",
               lambda r: [(a.get("roleDefinitionId"), a.get("directoryScopeId")) for a in r.value] == [(TEAMS_ADMIN, "/")])
    ctx.expect(megan.delete(f"/directoryRoles/{teams_role}/members/{diego_id}/$ref"), 204, "DELETE members/{diego}/$ref -> 204")
    ctx.expect(megan.get(f"{RA}?$filter=" + q(f"principalId eq '{diego_id}'")), 200, "...and the role assignment is gone",
               lambda r: r.value == [])

    # ------------------------------------------------------------------ memberOf / transitiveMemberOf
    ctx.expect(megan.get("/me/memberOf"), 200, "Megan's memberOf: her groups and the Global Administrator directoryRole",
               lambda r: any(x.get("@odata.type") == "#microsoft.graph.directoryRole" and x.get("roleTemplateId") == GLOBAL_ADMIN
                             and x.get("displayName") == "Global Administrator" for x in r.value)
               and HELPDESK_TEAM in ids(r.value))
    ctx.expect(lee.get("/me/memberOf"), 200, "Lee's memberOf: IT Helpdesk group + Power Platform Administrator role, no Global Administrator",
               lambda r: {(x.get("@odata.type"), x.get("roleTemplateId")) for x in r.value if x.get("@odata.type") == "#microsoft.graph.directoryRole"}
               == {("#microsoft.graph.directoryRole", POWER_PLATFORM_ADMIN)} and HELPDESK_TEAM in ids(r.value))
    ctx.expect(lee.get("/me/transitiveMemberOf"), 200, "Lee's transitiveMemberOf includes the role too",
               lambda r: ppa_role in ids(r.value) and HELPDESK_TEAM in ids(r.value))
    ctx.expect(lee.get("/me/memberOf/microsoft.graph.directoryRole"), 200, "OData cast memberOf/microsoft.graph.directoryRole -> roles only",
               lambda r: ids(r.value) == {ppa_role} and r.get("@odata.context", "").endswith("$metadata#directoryRoles"))
    ctx.expect(lee.get("/me/memberOf/microsoft.graph.group?$select=id,displayName"), 200, "OData cast memberOf/microsoft.graph.group -> groups only",
               lambda r: HELPDESK_TEAM in ids(r.value) and ppa_role not in ids(r.value))
    ctx.expect(adele.get("/me/memberOf"), 200, "Adele's memberOf: groups only, no directoryRole",
               lambda r: r.value and all(x.get("@odata.type") == "#microsoft.graph.group" for x in r.value) and HELPDESK_TEAM in ids(r.value))
    lee_client = fresh_client(ctx, megan, "lee-userread")
    lee_basic, token = narrow(ctx, lee_client, "lee", ["User.Read"])
    ctx.check("fresh client: Lee's token carries exactly User.Read", jwt_claims(token.get("access_token", "")).get("scp") == "User.Read", token)
    ctx.expect(lee_basic.get("/me/memberOf"), 200, "User.Read: /me/memberOf works (least privileged for the signed-in user)",
               lambda r: HELPDESK_TEAM in ids(r.value))
    ctx.expect(lee_basic.get("/me/memberOf/microsoft.graph.directoryRole"), 200,
               "User.Read cannot read directory roles: the role comes back with limited information (@odata.type + id only)",
               lambda r: [(x.get("id"), x.get("roleTemplateId"), x.get("displayName")) for x in r.value] == [(ppa_role, None, None)])
    ctx.expect(lee_basic.get(f"/users/{megan_id}/memberOf"), 403, "User.Read: another user's memberOf -> 403 (needs User.Read.All)")

    # ------------------------------------------------------------------ Azure RBAC (packs/azure.yaml)
    arm = lambda who: ctx.user(who, ["user_impersonation"], base=ARM, resource=ARM)  # noqa: E731
    lee_arm, adele_arm, megan_arm = arm("lee"), arm("adele"), arm("megan")
    sub = f"/subscriptions/{SUBSCRIPTION}"
    ctx.expect(lee_arm.get("/subscriptions?api-version=2022-12-01"), 200, "Lee lists the production subscription (not dev)",
               lambda r: [s.get("subscriptionId") for s in r.value] == [SUBSCRIPTION])
    by_lee = urllib.parse.quote(f"principalId eq '{lee_id}'")
    ctx.expect(lee_arm.get(f"{sub}/providers/Microsoft.Authorization/roleAssignments{AUTH_API}&$filter={by_lee}"), 200,
               "ARM role assignments for Lee: Contributor at the subscription scope",
               lambda r: [(x["properties"]["roleDefinitionId"].rsplit("/", 1)[-1], x["properties"]["scope"]) for x in r.value] == [(CONTRIBUTOR, sub)])
    ctx.expect(lee_arm.get(f"{sub}/providers/Microsoft.Authorization/permissions{AUTH_API}"), 200,
               "Permissions - List for Lee at the subscription: Contributor (actions *, notActions Microsoft.Authorization/*/Write)",
               lambda r: len(r.value) == 1 and r.value[0].get("actions") == ["*"] and "Microsoft.Authorization/*/Write" in r.value[0].get("notActions", []))
    ctx.expect(lee_arm.get(f"{sub}/resourceGroups/rg-contoso-prod/providers/Microsoft.Authorization/permissions{AUTH_API}"), 200,
               "...inherited at the resource group", lambda r: any(p.get("actions") == ["*"] for p in r.value))
    rg = f"{sub}/resourceGroups/rg-iam-lee-{ctx.marker}"
    ctx.expect(lee_arm.put(rg + RG_API, {"location": "westeurope", "tags": {"owner": "leeg"}}), (200, 201),
               "Contributor Lee creates a resource group (billing policy prerequisite)")
    ctx.expect(lee_arm.put(f"{rg}/providers/Microsoft.Authorization/roleAssignments/0b7c1d0e-0000-4000-8000-0000000000ee{AUTH_API}",
                           {"properties": {"roleDefinitionId": f"{sub}/providers/Microsoft.Authorization/roleDefinitions/{CONTRIBUTOR}",
                                           "principalId": adele_id, "principalType": "User"}}), 403,
               "...but cannot assign Azure roles (Contributor notActions) -> 403 AuthorizationFailed",
               lambda r: r.error.get("code") == "AuthorizationFailed")
    ctx.expect(lee_arm.delete(rg + RG_API), (200, 202), "Lee deletes his resource group")
    ctx.expect(lee_arm.get(f"/subscriptions/{DEV_SUBSCRIPTION}?api-version=2022-12-01"), 403, "Lee has no access to the dev subscription -> 403",
               lambda r: r.error.get("code") == "AuthorizationFailed")
    ctx.expect(adele_arm.get(f"{sub}/providers/Microsoft.Authorization/permissions{AUTH_API}"), 200,
               "Permissions - List for Adele at the subscription: none (no subscription-scope role)", lambda r: r.value == [])
    by_adele = urllib.parse.quote(f"principalId eq '{adele_id}'")
    ctx.expect(megan_arm.get(f"{sub}/providers/Microsoft.Authorization/roleAssignments{AUTH_API}&$filter={by_adele}"), 200,
               "Adele holds no Azure role assignment at the subscription scope",
               lambda r: all(x["properties"]["scope"] != sub for x in r.value))
    ctx.expect(adele_arm.put(f"{sub}/resourceGroups/rg-iam-adele-{ctx.marker}{RG_API}", {"location": "westeurope"}), 403,
               "Adele cannot create a resource group (no billing policy prerequisites) -> 403 AuthorizationFailed",
               lambda r: r.error.get("code") == "AuthorizationFailed")
    subs = adele_arm.get("/subscriptions?api-version=2022-12-01")
    ctx.check("Adele's subscription list holds at most the production subscription", subs.status == 200 and
              {s.get("subscriptionId") for s in subs.value} <= {SUBSCRIPTION}, subs)
    if subs.value:
        ctx.note("Adele still lists the production subscription through her pre-existing Reader role on rg-contoso-prod "
                 "(packs/azure.yaml seed, relied on by the azure module); she holds no subscription-scope role")

    # ------------------------------------------------------------------ Teams: IT Helpdesk / Copilot Studio support
    ctx.expect(megan.get(f"/teams/{HELPDESK_TEAM}"), 200, "the IT Helpdesk team exists", lambda r: r.get("displayName") == "IT Helpdesk")
    ctx.expect(megan.get(f"/teams/{HELPDESK_TEAM}/members"), 200, "IT Helpdesk members: Adele, Lee, Megan; owners Lee and Megan",
               lambda r: {m.get("userId") for m in r.value} == {adele_id, lee_id, megan_id}
               and {m.get("userId") for m in r.value if "owner" in (m.get("roles") or [])} == {lee_id, megan_id})
    ctx.expect(megan.get(f"/groups/{HELPDESK_TEAM}/owners?$select=id"), 200, "the team's Microsoft 365 group owners: Lee and Megan",
               lambda r: ids(r.value) == {lee_id, megan_id})
    for who, api in (("Adele", adele), ("Lee", lee)):
        ctx.expect(api.get("/me/joinedTeams"), 200, f"{who}'s joinedTeams include IT Helpdesk", lambda r: HELPDESK_TEAM in ids(r.value))
    ctx.expect(adele.get(f"/teams/{HELPDESK_TEAM}/channels"), 200, "Adele sees General and 'Copilot Studio support' (fixed channel id)",
               lambda r: {"General", "Copilot Studio support"} <= {x.get("displayName") for x in r.value}
               and any(x.get("id") == SUPPORT_CHANNEL and x.get("displayName") == "Copilot Studio support" for x in r.value))
    alex = ctx.user("alex", ["User.Read", "Team.ReadBasic.All", "Channel.ReadBasic.All"])
    ctx.expect(alex.get(f"/teams/{HELPDESK_TEAM}/channels"), 403, "Alex (not a member) cannot list IT Helpdesk channels -> 403")
    question = f"Hi IT, the installer asks for an admin - can you help? ({ctx.marker})"
    posted = ctx.expect(adele.post(f"/teams/{HELPDESK_TEAM}/channels/{SUPPORT_CHANNEL}/messages", {"body": {"contentType": "text", "content": question}}),
                        201, "Adele posts a support question in 'Copilot Studio support'",
                        lambda r: (r.get("from") or {}).get("user", {}).get("id") == adele_id)
    ctx.expect(lee.get(f"/teams/{HELPDESK_TEAM}/channels/{SUPPORT_CHANNEL}/messages"), 200, "Lee (owner) reads it",
               lambda r: posted.get("id") in ids(r.value))
    chats = lee.get("/me/chats?$expand=members")
    ctx.check("no 1:1 chat between Adele and Lee is pre-created (the scenario creates it)", chats.status == 200 and not any(
        x.get("chatType") == "oneOnOne" and {m.get("userId") for m in x.get("members") or []} == {adele_id, lee_id} for x in chats.value), chats)
