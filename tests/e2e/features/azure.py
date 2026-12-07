"""Azure end to end: Resource Manager (subscriptions, resource groups, providers, resources, async operations, tags,
ARM template deployments), Azure RBAC (role definitions, role assignments, inheritance, AuthorizationFailed), the Key
Vault secrets data plane (versions, soft delete, recover/purge, data-plane RBAC, the 401 challenge the SDKs rely on),
app-only access and a user-assigned managed identity (ARM resource -> Entra service principal -> IMDS token).

Expectations follow learn.microsoft.com: azure-resource-manager (async operations, RBAC errors, tags), rest/api/resources,
rest/api/authorization, azure/key-vault/general/authentication-requests-and-responses, rest/api/keyvault/secrets.
"""
import re
import time
import urllib.parse
import uuid

import harness
from harness import AGENT_APP, SUBSCRIPTION, TENANT, USERS, jwt_claims

NAME = "azure"
TITLE = "Azure: ARM, RBAC, deployments, Key Vault data plane, app access, managed identity"

ARM = "https://management.azure.com"
VAULT_RESOURCE = "https://vault.azure.net"
DEV_SUBSCRIPTION = "1a2b3c4d-5e6f-7a8b-9c0d-e1f2a3b4c5d6"
RG_API = "?api-version=2021-04-01"
ST_API = "?api-version=2023-01-01"
KV_API = "?api-version=2023-07-01"
AUTH_API = "?api-version=2022-04-01"
SECRETS_API = "?api-version=7.4"
ROLES = {"Owner": "8e3af657-a8ff-443c-a75c-2fe8c4bcb635", "Contributor": "b24988ac-6180-42a0-ab88-20f7382dd24c",
         "Reader": "acdd72a7-3385-48ef-bd42-f606fba81ae7", "Key Vault Secrets Officer": "b86a8fe4-44ce-4948-aee5-eccb2c155cd7",
         "Key Vault Secrets User": "4633458b-17de-408a-b874-0445c86b69e6"}
PROD_RG = f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-contoso-prod"
PROD_VAULT = "kv-contoso-prod"
AGENT_SP = "c0ffee00-0000-4000-8000-00000000a9e1"


def role_id(name, subscription=SUBSCRIPTION):
    return f"/subscriptions/{subscription}/providers/Microsoft.Authorization/roleDefinitions/{ROLES[name]}"


def assignment(role, principal, principal_type="User", subscription=SUBSCRIPTION):
    body = {"properties": {"roleDefinitionId": role_id(role, subscription), "principalId": principal}}
    if principal_type:
        body["properties"]["principalType"] = principal_type
    return body


def run(ctx):
    t = ctx.transport
    mk = ctx.marker
    megan_id, adele_id, alex_id = USERS["megan"][0], USERS["adele"][0], USERS["alex"][0]

    # ------------------------------------------------------------------ tokens
    arm = lambda who: ctx.user(who, ["user_impersonation"], base=ARM, resource=ARM)  # noqa: E731
    megan, adele, alex = arm("megan"), arm("adele"), arm("alex")
    c = megan.claims
    ctx.check("ARM token (ROPC): aud management, scp user_impersonation, Megan's oid/tid",
              c.get("aud", "").rstrip("/") in (ARM, "https://management.core.windows.net") and "user_impersonation" in c.get("scp", "").split()
              and c.get("oid") == megan_id and c.get("tid") == TENANT, c)
    kv_base = f"https://{PROD_VAULT}.vault.azure.net"
    vault = lambda who, base=kv_base: ctx.user(who, ["user_impersonation"], base=base, resource=VAULT_RESOURCE)  # noqa: E731
    kv_megan, kv_adele = vault("megan"), vault("adele")
    ctx.check("Key Vault token: aud https://vault.azure.net", kv_megan.claims.get("aud", "").rstrip("/") == VAULT_RESOURCE, kv_megan.claims)
    app_arm = ctx.app(base=ARM, resource=ARM)
    ctx.check("app token (client credentials) for ARM: app-only (idtyp app / no scp), appid = the confidential client",
              app_arm.claims.get("appid", app_arm.claims.get("azp")) == AGENT_APP and not app_arm.claims.get("scp"), app_arm.claims)

    # ------------------------------------------------------------------ subscriptions
    subs = megan.get("/subscriptions?api-version=2022-12-01")
    ctx.expect(subs, 200, "Megan (Owner prod, Contributor dev) lists both subscriptions with tenantId/state",
               lambda r: {s.get("subscriptionId") for s in r.value} == {SUBSCRIPTION, DEV_SUBSCRIPTION}
               and all(s.get("tenantId") == TENANT and s.get("state") == "Enabled" for s in r.value))
    ctx.expect(adele.get("/subscriptions?api-version=2022-12-01"), 200,
               "Adele (Reader on one resource group only) sees the production subscription, not dev",
               lambda r: [s.get("subscriptionId") for s in r.value] == [SUBSCRIPTION])
    ctx.expect(alex.get("/subscriptions?api-version=2022-12-01"), 200, "Alex (no role assignment) sees no subscription", lambda r: r.value == [])
    ctx.expect(megan.get("/subscriptions"), 400, "api-version is required: 400 MissingApiVersionParameter in the ARM error shape",
               lambda r: r.error.get("code") == "MissingApiVersionParameter" and r.error.get("message") and set(r.json) == {"error"})
    ctx.expect(megan.get(f"/subscriptions/{uuid.uuid4()}?api-version=2022-12-01"), 404, "unknown subscription -> 404 SubscriptionNotFound",
               lambda r: r.error.get("code") == "SubscriptionNotFound")
    graph_token = ctx.user("megan", ["User.Read"]).token
    ctx.expect(t.request("GET", f"{ARM}/subscriptions?api-version=2022-12-01", {"Authorization": f"Bearer {graph_token}"}), 401,
               "a Graph token presented to ARM -> 401 (audience validated)", lambda r: r.error.get("code"))
    ctx.expect(ctx.anonymous(ARM).get("/subscriptions?api-version=2022-12-01"), 401,
               "ARM call without a token -> 401 AuthenticationFailed \"The 'Authorization' header is missing.\" with the Bearer challenge",
               lambda r: r.error.get("code") == "AuthenticationFailed" and "'Authorization' header is missing" in r.error.get("message", "")
               and 'error="invalid_token"' in r.headers.get("www-authenticate", ""))

    # ------------------------------------------------------------------ resource groups
    rg_name = f"rg-e2e-{mk}"
    rg = f"/subscriptions/{SUBSCRIPTION}/resourceGroups/{rg_name}"
    created = megan.put(rg + RG_API, {"location": "West Europe", "tags": {"env": "e2e"}})
    ctx.expect(created, 201, "PUT resource group -> 201 Created (location normalised, provisioningState Succeeded, tags)",
               lambda r: r.get("location") == "westeurope" and r.get("properties", {}).get("provisioningState") == "Succeeded"
               and r.get("tags") == {"env": "e2e"} and r.get("id") == rg and r.get("type") == "Microsoft.Resources/resourceGroups")
    ctx.expect(megan.put(rg + RG_API, {"location": "westeurope", "tags": {"env": "e2e", "run": mk}}), 200, "PUT again -> 200 OK (update)",
               lambda r: r.get("tags") == {"env": "e2e", "run": mk})
    ctx.expect(megan.put(f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-nolocation-{mk}" + RG_API, {"tags": {}}), 400,
               "PUT resource group without location -> 400 LocationRequired", lambda r: r.error.get("code") == "LocationRequired")
    ctx.expect(megan.call("HEAD", rg + RG_API), 204, "HEAD resource group (check existence) -> 204")
    ctx.expect(megan.call("HEAD", f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-missing-{mk}" + RG_API), 404, "HEAD a missing resource group -> 404")
    ctx.expect(megan.patch(rg + RG_API, {"tags": {"env": "e2e-patched"}}), 200, "PATCH resource group tags -> the tags object is replaced",
               lambda r: r.get("tags") == {"env": "e2e-patched"})
    ctx.expect(adele.get(f"/subscriptions/{SUBSCRIPTION}/resourcegroups" + RG_API), 200,
               "Adele lists only the resource group she can read", lambda r: [x.get("name") for x in r.value] == ["rg-contoso-prod"])
    denied = adele.put(f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-adele-{mk}" + RG_API, {"location": "westeurope"})
    ctx.expect(denied, 403, "Reader cannot create a resource group: 403 AuthorizationFailed with the documented message",
               lambda r: r.error.get("code") == "AuthorizationFailed" and "does not have authorization to perform action "
               "'Microsoft.Resources/subscriptions/resourceGroups/write' over scope" in r.error.get("message", ""))

    # ------------------------------------------------------------------ resource providers
    kvp = megan.get(f"/subscriptions/{SUBSCRIPTION}/providers/Microsoft.KeyVault" + RG_API)
    ctx.expect(kvp, 200, "GET provider: Registered, resourceTypes with apiVersions",
               lambda r: r.get("registrationState") == "Registered" and any(x.get("resourceType") == "vaults" and x.get("apiVersions") for x in r.get("resourceTypes")))
    dev_rg = f"/subscriptions/{DEV_SUBSCRIPTION}/resourceGroups/rg-contoso-dev"
    ctx.expect(megan.post(f"/subscriptions/{DEV_SUBSCRIPTION}/providers/Microsoft.Cdn/unregister" + RG_API), 200, "unregister a provider (dev subscription)",
               lambda r: r.get("registrationState") in ("Unregistering", "NotRegistered"))
    cdn = f"{dev_rg}/providers/Microsoft.Cdn/profiles/cdn-e2e-{mk}?api-version=2023-05-01"
    ctx.expect(megan.put(cdn, {"location": "global", "sku": {"name": "Standard_Microsoft"}}), 409,
               "PUT on an unregistered namespace -> 409 MissingSubscriptionRegistration", lambda r: r.error.get("code") == "MissingSubscriptionRegistration")
    ctx.expect(adele.post(f"/subscriptions/{SUBSCRIPTION}/providers/Microsoft.Cdn/register" + RG_API), 403, "Reader cannot register a provider -> 403")
    ctx.expect(megan.post(f"/subscriptions/{DEV_SUBSCRIPTION}/providers/Microsoft.Cdn/register" + RG_API), 200, "register the provider again",
               lambda r: r.get("registrationState") in ("Registering", "Registered"))
    ctx.expect(megan.put(cdn, {"location": "global", "sku": {"name": "Standard_Microsoft"}}), (200, 201), "after registration the PUT succeeds")
    megan.delete(cdn)

    # ------------------------------------------------------------------ resources: async provisioning, validation, tags, actions
    st_name = f"ste2e{mk}"
    st = f"{rg}/providers/Microsoft.Storage/storageAccounts/{st_name}"
    put = megan.put(st + ST_API, {"location": "westeurope", "sku": {"name": "Standard_LRS"}, "kind": "StorageV2", "tags": {"cost": "1"}})
    poll = put.headers.get("azure-asyncoperation") or put.headers.get("location")
    ctx.expect(put, (200, 201, 202), "PUT storage account (long-running) -> accepted with an Azure-AsyncOperation/Location polling URL",
               lambda r: poll and poll.startswith(ARM))
    status = megan.get(poll) if poll else put
    ctx.expect(status, (200, 204), "polling the async operation -> Succeeded", lambda r: r.status == 204 or r.get("status") == "Succeeded")
    ctx.expect(megan.get(st + ST_API), 200, "the account exists: provisioningState Succeeded, primary endpoints, systemData.createdBy",
               lambda r: r.get("properties", {}).get("provisioningState") == "Succeeded"
               and r.get("properties", {}).get("primaryEndpoints", {}).get("blob") == f"https://{st_name}.blob.core.windows.net/"
               and r.get("systemData", {}).get("createdBy") == "megan@contoso.com")
    ctx.expect(megan.put(f"{rg}/providers/Microsoft.Storage/storageAccounts/Bad_Name" + ST_API, {"location": "westeurope"}), 400,
               "invalid storage account name -> 400 AccountNameInvalid", lambda r: r.error.get("code") == "AccountNameInvalid")
    ctx.expect(megan.put(st + "?api-version=1999-01-01", {"location": "westeurope"}), 400,
               "unsupported api-version -> 400 NoRegisteredProviderFound listing the supported versions",
               lambda r: r.error.get("code") == "NoRegisteredProviderFound" and "2023-01-01" in r.error.get("message", ""))
    ctx.expect(megan.put(f"{rg}/providers/Microsoft.Storage/storageAccounts/stcontosoprod" + ST_API, {"location": "westeurope"}), 409,
               "a storage account name taken elsewhere -> 409 StorageAccountAlreadyTaken", lambda r: r.error.get("code") == "StorageAccountAlreadyTaken")
    ctx.expect(megan.put(f"{rg}/providers/Microsoft.Storage/storageAccounts/stbadloc{mk}" + ST_API, {"location": "atlantis"}), 400,
               "unknown location -> 400 LocationNotAvailableForResourceType", lambda r: r.error.get("code") == "LocationNotAvailableForResourceType")
    ctx.expect(megan.patch(st + ST_API, {"tags": {"cost": "42", "owner": "megan"}}), 200, "PATCH resource tags -> replaced tag set",
               lambda r: r.get("tags") == {"cost": "42", "owner": "megan"})
    flt = urllib.parse.quote("resourceType eq 'Microsoft.Storage/storageAccounts'")
    ctx.expect(megan.get(f"{rg}/resources{RG_API}&$filter={flt}"), 200, "list resources in the group with $filter=resourceType eq",
               lambda r: [x.get("name") for x in r.value] == [st_name])
    tag_flt = urllib.parse.quote("tagName eq 'owner' and tagValue eq 'megan'")
    ctx.expect(megan.get(f"/subscriptions/{SUBSCRIPTION}/resources{RG_API}&$filter={tag_flt}"), 200, "list resources by tagName/tagValue",
               lambda r: st_name in [x.get("name") for x in r.value])
    merge = megan.patch(f"{st}/providers/Microsoft.Resources/tags/default{RG_API}", {"operation": "Merge", "properties": {"tags": {"team": "e2e"}}})
    ctx.expect(merge, 200, "Tags - Update At Scope (PATCH .../providers/Microsoft.Resources/tags/default, Merge) merges into the resource tags",
               lambda r: (r.get("properties") or {}).get("tags", {}).get("team") == "e2e" and megan.get(st + ST_API).get("tags", {}).get("team") == "e2e")
    keys = megan.post(f"{st}/listKeys{ST_API}")
    ctx.expect(keys, 200, "POST listKeys action -> two keys", lambda r: [k.get("keyName") for k in r.get("keys") or []] == ["key1", "key2"])
    prod_st = f"{PROD_RG}/providers/Microsoft.Storage/storageAccounts/stcontosoprod"
    ctx.expect(adele.get(prod_st + ST_API), 200, "Reader reads a resource in her resource group")
    ctx.expect(adele.post(f"{prod_st}/listKeys{ST_API}"), 403, "Reader cannot run the listKeys action -> 403 AuthorizationFailed",
               lambda r: r.error.get("code") == "AuthorizationFailed" and "listKeys/action" in r.error.get("message", ""))
    ctx.expect(adele.patch(prod_st + ST_API, {"tags": {"x": "y"}}), 403, "Reader cannot PATCH -> 403")
    ctx.expect(megan.get(f"{rg}/providers/Microsoft.Storage/storageAccounts/stmissing{mk}" + ST_API), 404, "missing resource -> 404 ResourceNotFound",
               lambda r: r.error.get("code") == "ResourceNotFound")
    ctx.expect(megan.get(f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-missing-{mk}/providers/Microsoft.Storage/storageAccounts/x" + ST_API), 404,
               "resource in a missing group -> 404 ResourceGroupNotFound", lambda r: r.error.get("code") == "ResourceGroupNotFound")

    # ------------------------------------------------------------------ ARM template deployments
    template = {
        "$schema": "https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#", "contentVersion": "1.0.0.0",
        "parameters": {"prefix": {"type": "string"}, "sku": {"type": "string", "defaultValue": "Standard_LRS"}},
        "variables": {"name": "[concat(parameters('prefix'), uniqueString(resourceGroup().id))]"},
        "resources": [{"type": "Microsoft.Storage/storageAccounts", "apiVersion": "2023-01-01", "name": "[variables('name')]",
                       "location": "[resourceGroup().location]", "sku": {"name": "[parameters('sku')]"}, "kind": "StorageV2", "tags": {"deployedBy": "arm"}}],
        "outputs": {"accountName": {"type": "string", "value": "[variables('name')]"},
                    "blob": {"type": "string", "value": "[reference(resourceId('Microsoft.Storage/storageAccounts', variables('name'))).primaryEndpoints.blob]"}},
    }
    props = {"mode": "Incremental", "template": template, "parameters": {"prefix": {"value": "dep"}}}
    dep = f"{rg}/providers/Microsoft.Resources/deployments/e2e-{mk}"
    ctx.expect(megan.post(f"{rg}/providers/Microsoft.Resources/deployments/validate-{mk}/validate{RG_API}", {"properties": props}), 200,
               "POST deployments/{new name}/validate -> 200 (template validated without deploying)",
               lambda r: (r.get("properties") or {}).get("provisioningState") == "Succeeded")
    deployed = megan.put(dep + RG_API, {"properties": props})
    outputs = (deployed.get("properties") or {}).get("outputs") or {}
    account = (outputs.get("accountName") or {}).get("value", "")
    ctx.expect(deployed, (200, 201), "PUT deployment: Succeeded with evaluated outputs (variables, uniqueString, reference())",
               lambda r: r.get("properties", {}).get("provisioningState") == "Succeeded" and account.startswith("dep")
               and (outputs.get("blob") or {}).get("value") == f"https://{account}.blob.core.windows.net/")
    out_ids = [x.get("id") for x in (deployed.get("properties") or {}).get("outputResources") or []]
    ctx.expect(megan.get(f"{rg}/providers/Microsoft.Storage/storageAccounts/{account}" + ST_API), 200,
               "the template's resource exists with the template's properties", lambda r: r.get("tags") == {"deployedBy": "arm"} and r.get("id") in out_ids)
    ctx.expect(megan.get(dep + RG_API), 200, "GET deployment -> Succeeded, parameters echoed",
               lambda r: r.get("properties", {}).get("provisioningState") == "Succeeded" and r.get("properties", {}).get("parameters", {}).get("prefix"))
    ops = megan.get(f"{dep}/operations{RG_API}")
    ctx.expect(ops, 200, "deployment operations: one Create operation per deployed resource (targetResource, provisioningState)",
               lambda r: sorted((o.get("properties") or {}).get("targetResource", {}).get("id") for o in r.value) == sorted(out_ids) and r.value
               and all((o.get("properties") or {}).get("provisioningOperation") == "Create"
                       and (o.get("properties") or {}).get("provisioningState") == "Succeeded" for o in r.value))
    ctx.expect(megan.get(f"{rg}/providers/Microsoft.Resources/deployments{RG_API}"), 200, "list deployments of the group",
               lambda r: f"e2e-{mk}" in [x.get("name") for x in r.value])
    bad_tpl = dict(template, resources=[dict(template["resources"][0], name="Invalid_Name")])
    failed = megan.put(f"{rg}/providers/Microsoft.Resources/deployments/bad-{mk}{RG_API}", {"properties": dict(props, template=bad_tpl)})
    ctx.check("a deployment whose resource is invalid fails (400 InvalidTemplateDeployment preflight, or provisioningState Failed with details)",
              (failed.status == 400 and failed.error.get("code")) or
              (failed.status in (200, 201) and failed.get("properties", {}).get("provisioningState") == "Failed"
               and "AccountNameInvalid" in str(failed.get("properties", {}).get("error"))), failed)
    ctx.expect(adele.put(f"{PROD_RG}/providers/Microsoft.Resources/deployments/adele-{mk}{RG_API}", {"properties": props}), 403,
               "Reader cannot deploy -> 403 AuthorizationFailed", lambda r: r.error.get("code") == "AuthorizationFailed")

    # ------------------------------------------------------------------ RBAC: role definitions and assignments
    defs = megan.get(f"/subscriptions/{SUBSCRIPTION}/providers/Microsoft.Authorization/roleDefinitions{AUTH_API}")
    names = {d.get("properties", {}).get("roleName"): d for d in defs.value}
    ctx.expect(defs, 200, "roleDefinitions list: built-in roles with permissions (Owner */ Contributor notActions / Reader */read)",
               lambda r: {"Owner", "Contributor", "Reader"} <= set(names)
               and names["Reader"]["properties"]["permissions"][0]["actions"] == ["*/read"]
               and "Microsoft.Authorization/*/Write" in names["Contributor"]["properties"]["permissions"][0]["notActions"])
    reader_flt = urllib.parse.quote("roleName eq 'Reader'")
    ctx.expect(megan.get(f"/subscriptions/{SUBSCRIPTION}/providers/Microsoft.Authorization/roleDefinitions{AUTH_API}&$filter={reader_flt}"), 200,
               "roleDefinitions $filter=roleName eq 'Reader' -> exactly Reader", lambda r: [d.get("properties", {}).get("roleName") for d in r.value] == ["Reader"])
    ctx.expect(megan.get(f"{role_id('Reader')}{AUTH_API}"), 200, "GET role definition by id", lambda r: r.get("properties", {}).get("roleName") == "Reader"
               and r.get("name") == ROLES["Reader"])
    ra_name = str(uuid.uuid4())
    ra = f"{rg}/providers/Microsoft.Authorization/roleAssignments/{ra_name}"
    ctx.expect(alex.get(rg + RG_API), 403, "before the assignment Alex cannot read the group (403 AuthorizationFailed)",
               lambda r: r.error.get("code") == "AuthorizationFailed")
    made = megan.put(ra + AUTH_API, assignment("Reader", alex_id))
    ctx.expect(made, 201, "Owner assigns Reader to Alex at the resource group -> 201 with scope/principalId/roleDefinitionId",
               lambda r: r.get("properties", {}).get("scope") == rg and r.get("properties", {}).get("principalId") == alex_id
               and r.get("properties", {}).get("roleDefinitionId", "").endswith(ROLES["Reader"]))
    ctx.expect(megan.put(f"{rg}/providers/Microsoft.Authorization/roleAssignments/{uuid.uuid4()}{AUTH_API}", assignment("Reader", alex_id)), 409,
               "the same principal/role/scope under another name -> 409 RoleAssignmentExists", lambda r: r.error.get("code") == "RoleAssignmentExists")
    ctx.expect(megan.put(f"{rg}/providers/Microsoft.Authorization/roleAssignments/{uuid.uuid4()}{AUTH_API}", assignment("Reader", str(uuid.uuid4()), None)), 400,
               "unknown principal (no principalType) -> 400 PrincipalNotFound", lambda r: r.error.get("code") == "PrincipalNotFound")
    ctx.expect(megan.put(f"{rg}/providers/Microsoft.Authorization/roleAssignments/{uuid.uuid4()}{AUTH_API}",
                         {"properties": {"roleDefinitionId": f"/subscriptions/{SUBSCRIPTION}/providers/Microsoft.Authorization/roleDefinitions/{uuid.uuid4()}",
                                         "principalId": alex_id}}), 400,
               "unknown role definition -> 400 RoleDefinitionDoesNotExist", lambda r: r.error.get("code") == "RoleDefinitionDoesNotExist")
    ctx.expect(megan.get(f"{rg}/providers/Microsoft.Authorization/roleAssignments{AUTH_API}"), 200, "list role assignments at the group",
               lambda r: ra_name in [x.get("name") for x in r.value])
    by_principal = urllib.parse.quote(f"principalId eq '{alex_id}'")
    ctx.expect(megan.get(f"/subscriptions/{SUBSCRIPTION}/providers/Microsoft.Authorization/roleAssignments{AUTH_API}&$filter={by_principal}"), 200,
               "list role assignments at the subscription with $filter=principalId eq -> Alex's assignment only",
               lambda r: [x.get("name") for x in r.value] == [ra_name])
    ctx.expect(alex.get(rg + RG_API), 200, "the assignment takes effect: Alex reads the group")
    ctx.expect(alex.get(st + ST_API), 200, "...and inherits read on resources below it")
    ctx.expect(alex.patch(st + ST_API, {"tags": {}}), 403, "...but Reader cannot write", lambda r: r.error.get("code") == "AuthorizationFailed")
    ctx.expect(adele.put(f"{PROD_RG}/providers/Microsoft.Authorization/roleAssignments/{uuid.uuid4()}{AUTH_API}", assignment("Reader", alex_id)), 403,
               "Reader cannot create role assignments (roleAssignments/write)",
               lambda r: "Microsoft.Authorization/roleAssignments/write" in r.error.get("message", ""))
    ctx.expect(megan.put(f"/subscriptions/{DEV_SUBSCRIPTION}/resourceGroups/rg-contoso-dev/providers/Microsoft.Authorization/roleAssignments/{uuid.uuid4()}{AUTH_API}",
                         assignment("Reader", alex_id, subscription=DEV_SUBSCRIPTION)), 403,
               "Contributor (Megan on dev) cannot assign roles (notActions Microsoft.Authorization/*/Write)",
               lambda r: r.error.get("code") == "AuthorizationFailed")
    ctx.expect(megan.delete(ra + AUTH_API), 200, "DELETE role assignment -> 200")
    ctx.expect(alex.get(rg + RG_API), 403, "after removal Alex is denied again")
    ctx.expect(megan.delete(ra + AUTH_API), 204, "DELETE again -> 204 (nothing to delete)")

    # ------------------------------------------------------------------ app-only ARM access
    ctx.expect(app_arm.get("/subscriptions?api-version=2022-12-01"), 200, "app without ARM roles lists no subscription", lambda r: r.value == [])
    ctx.expect(app_arm.get(f"{PROD_RG}{RG_API}"), 403, "app without ARM roles -> 403 AuthorizationFailed naming the app",
               lambda r: r.error.get("code") == "AuthorizationFailed" and AGENT_APP in r.error.get("message", ""))

    # ------------------------------------------------------------------ Key Vault data plane
    anon = t.request("GET", f"{kv_base}/secrets{SECRETS_API}", {"Accept": "application/json"})
    challenge = anon.headers.get("www-authenticate", "")
    ctx.expect(anon, 401, "tokenless Key Vault request -> 401 with WWW-Authenticate: Bearer authorization=<authority>, resource=https://vault.azure.net",
               lambda r: challenge.startswith("Bearer ") and f'authorization="https://login.microsoftonline.com/{TENANT}"' in challenge
               and f'resource="{VAULT_RESOURCE}"' in challenge)
    ctx.expect(kv_megan.get("/secrets"), 400, "Key Vault requires api-version -> 400")
    sname = f"e2e-{mk}"
    now = int(time.time())
    v1 = kv_megan.put(f"/secrets/{sname}{SECRETS_API}", {"value": "first", "contentType": "text/plain", "tags": {"stage": "one"}})
    v1_id = v1.get("id", "")
    ctx.expect(v1, 200, "Set Secret -> SecretBundle: versioned id, value, contentType, tags, attributes (enabled, created/updated epoch seconds)",
               lambda r: v1_id.startswith(f"{kv_base}/secrets/{sname}/") and r.get("value") == "first" and r.get("contentType") == "text/plain"
               and r.get("tags") == {"stage": "one"} and r.get("attributes", {}).get("enabled") is True
               and abs(int(r.get("attributes", {}).get("created", 0)) - now) < 86400 and r.get("attributes", {}).get("recoveryLevel"))
    v2 = kv_megan.put(f"/secrets/{sname}{SECRETS_API}", {"value": "second"})
    v2_id = v2.get("id", "")
    ctx.expect(v2, 200, "Set Secret again -> a new version; tags/contentType are not inherited from the previous version",
               lambda r: v2_id != v1_id and r.get("value") == "second" and not r.get("tags") and not r.get("contentType"))
    ctx.expect(kv_megan.get(f"/secrets/{sname}{SECRETS_API}"), 200, "Get Secret (no version) -> the latest value", lambda r: r.get("value") == "second" and r.get("id") == v2_id)
    ctx.expect(kv_megan.get(f"/secrets/{sname}/{v1_id.rsplit('/', 1)[-1]}{SECRETS_API}"), 200, "Get Secret by version -> that version's value",
               lambda r: r.get("value") == "first")
    listed = kv_megan.get(f"/secrets{SECRETS_API}")
    mine = [x for x in listed.value if x.get("id") == f"{kv_base}/secrets/{sname}"]
    ctx.expect(listed, 200, "Get Secrets -> SecretItems: unversioned id, attributes, no value",
               lambda r: len(mine) == 1 and "value" not in mine[0] and mine[0].get("attributes"))
    versions = kv_megan.get(f"/secrets/{sname}/versions{SECRETS_API}")
    ctx.expect(versions, 200, "Get Secret Versions -> both versioned ids, no values",
               lambda r: sorted(x.get("id") for x in r.value) == sorted([v1_id, v2_id]) and all("value" not in x for x in r.value))
    upd = kv_megan.patch(f"/secrets/{sname}{SECRETS_API}", {"attributes": {"enabled": False}, "contentType": "application/json", "tags": {"stage": "two"}})
    ctx.expect(upd, 200, "Update Secret (PATCH) changes attributes of the current version: same id, merged attributes, value untouched",
               lambda r: r.get("id") == v2_id and r.get("attributes", {}).get("enabled") is False and r.get("attributes", {}).get("recoveryLevel")
               and r.get("contentType") == "application/json" and r.get("tags") == {"stage": "two"} and r.get("value") in (None, "second"))
    ctx.expect(kv_megan.get(f"/secrets/{sname}/versions{SECRETS_API}"), 200, "the version list reflects the update (no extra version)",
               lambda r: len(r.value) == 2 and any(x.get("id") == v2_id and x.get("attributes", {}).get("enabled") is False for x in r.value))
    forbidden = kv_adele.get(f"/secrets/{sname}{SECRETS_API}")
    ctx.expect(forbidden, 403, "Adele (no data-plane role) -> 403 Forbidden, innererror ForbiddenByRbac, message names the action",
               lambda r: r.error.get("code") == "Forbidden" and (r.error.get("innererror") or {}).get("code") == "ForbiddenByRbac"
               and "Microsoft.KeyVault/vaults/secrets/getSecret/action" in r.error.get("message", "") and "Assignment: (not found)" in r.error.get("message", ""))
    kv_app = ctx.app(base=kv_base, resource=VAULT_RESOURCE)
    ctx.expect(kv_app.get(f"/secrets/{sname}{SECRETS_API}"), 200, "app (client credentials) with Key Vault Secrets User reads the secret",
               lambda r: r.get("value") == "second")
    ctx.expect(kv_app.put(f"/secrets/{sname}{SECRETS_API}", {"value": "app"}), 403, "...but cannot set it (setSecret needs Secrets Officer)",
               lambda r: (r.error.get("innererror") or {}).get("code") == "ForbiddenByRbac")
    ctx.expect(kv_megan.get(f"/secrets/missing-{mk}{SECRETS_API}"), 404, "missing secret -> 404 SecretNotFound", lambda r: r.error.get("code") == "SecretNotFound")
    deleted = kv_megan.delete(f"/secrets/{sname}{SECRETS_API}")
    ctx.expect(deleted, 200, "Delete Secret -> DeletedSecretBundle (recoveryId, deletedDate, scheduledPurgeDate), no value",
               lambda r: r.get("recoveryId") == f"{kv_base}/deletedsecrets/{sname}" and r.get("deletedDate") and r.get("scheduledPurgeDate")
               and int(r.get("scheduledPurgeDate")) > int(r.get("deletedDate")) and "value" not in r.json)
    ctx.expect(kv_megan.get(f"/secrets/{sname}{SECRETS_API}"), 404, "the deleted secret is gone from /secrets")
    ctx.expect(kv_megan.put(f"/secrets/{sname}{SECRETS_API}", {"value": "reuse"}), 409,
               "re-using a soft-deleted name -> 409 Conflict (ObjectIsDeletedButRecoverable)",
               lambda r: r.error.get("code") == "Conflict" and (r.error.get("innererror") or {}).get("code") == "ObjectIsDeletedButRecoverable")
    ctx.expect(kv_megan.get(f"/deletedsecrets{SECRETS_API}"), 200, "Get Deleted Secrets lists it",
               lambda r: f"{kv_base}/deletedsecrets/{sname}" in [x.get("recoveryId") for x in r.value])
    rec = kv_megan.post(f"/deletedsecrets/{sname}/recover{SECRETS_API}")
    ctx.expect(rec, 200, "Recover Deleted Secret -> the secret under its last version id", lambda r: r.get("id") == v2_id)
    ctx.expect(kv_megan.get(f"/secrets/{sname}/versions{SECRETS_API}"), 200, "recovery restores the whole version history",
               lambda r: sorted(x.get("id") for x in r.value) == sorted([v1_id, v2_id]))
    ctx.expect(kv_megan.get(f"/secrets/{sname}/{v1_id.rsplit('/', 1)[-1]}{SECRETS_API}"), 200, "...including old version values",
               lambda r: r.get("value") == "first")
    kv_megan.delete(f"/secrets/{sname}{SECRETS_API}")
    ctx.expect(kv_megan.delete(f"/deletedsecrets/{sname}{SECRETS_API}"), 204, "Purge Deleted Secret -> 204")
    ctx.expect(kv_megan.get(f"/deletedsecrets/{sname}{SECRETS_API}"), 404, "purged: no deleted secret any more")
    ctx.expect(kv_megan.post(f"/deletedsecrets/{sname}/recover{SECRETS_API}"), 404, "purged secrets cannot be recovered")

    # A new RBAC vault: control-plane Owner does not imply data-plane access.
    kv_name = f"kv-e2e-{mk}"
    new_vault = megan.put(f"{rg}/providers/Microsoft.KeyVault/vaults/{kv_name}{KV_API}",
                          {"location": "westeurope", "properties": {"tenantId": TENANT, "sku": {"family": "A", "name": "standard"}, "enableRbacAuthorization": True}})
    ctx.expect(new_vault, (200, 201), "PUT Key Vault (ARM): vaultUri, tenantId, RBAC authorization",
               lambda r: r.get("properties", {}).get("vaultUri") == f"https://{kv_name}.vault.azure.net/" and r.get("properties", {}).get("tenantId") == TENANT)
    kv_new = vault("megan", f"https://{kv_name}.vault.azure.net")
    ctx.expect(kv_new.put(f"/secrets/s1{SECRETS_API}", {"value": "x"}), 403, "Owner of the vault resource has no data-plane access (403 ForbiddenByRbac)",
               lambda r: (r.error.get("innererror") or {}).get("code") == "ForbiddenByRbac")
    ctx.expect(megan.put(f"{rg}/providers/Microsoft.KeyVault/vaults/{kv_name}/providers/Microsoft.Authorization/roleAssignments/{uuid.uuid4()}{AUTH_API}",
                         assignment("Key Vault Secrets Officer", megan_id)), 201, "assign Key Vault Secrets Officer at the vault scope")
    ctx.expect(kv_new.put(f"/secrets/s1{SECRETS_API}", {"value": "x"}), 200, "with the data-plane role the secret is set",
               lambda r: r.get("id", "").startswith(f"https://{kv_name}.vault.azure.net/secrets/s1/"))
    ctx.expect(kv_megan.get(f"/secrets/s1{SECRETS_API}"), 404, "vaults are isolated (s1 is not in kv-contoso-prod)")

    # ------------------------------------------------------------------ user-assigned managed identity
    mi = megan.put(f"{rg}/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id-e2e-{mk}?api-version=2023-01-31", {"location": "westeurope"})
    mi_props = mi.get("properties") or {}
    ctx.expect(mi, (200, 201), "create a user-assigned managed identity: principalId, clientId, tenantId",
               lambda r: mi_props.get("principalId") and mi_props.get("clientId") and mi_props.get("tenantId") == TENANT)
    graph = ctx.user("megan", ["Application.Read.All"])
    ctx.expect(graph.get(f"/servicePrincipals/{mi_props.get('principalId')}?$select=id,appId,servicePrincipalType"), 200,
               "its service principal exists in Entra ID (servicePrincipalType ManagedIdentity, appId = clientId)",
               lambda r: r.get("servicePrincipalType") == "ManagedIdentity" and r.get("appId") == mi_props.get("clientId"))
    ctx.expect(megan.put(f"{PROD_RG}/providers/Microsoft.KeyVault/vaults/{PROD_VAULT}/providers/Microsoft.Authorization/roleAssignments/{uuid.uuid4()}{AUTH_API}",
                         assignment("Key Vault Secrets User", mi_props.get("principalId"), "ServicePrincipal")), 201,
               "grant the identity Key Vault Secrets User on kv-contoso-prod")
    kv_megan.put(f"/secrets/mi-{mk}{SECRETS_API}", {"value": "for the identity"})
    if harness.WATCHED.match("169.254.169.254"):
        imds = f"http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource={urllib.parse.quote(VAULT_RESOURCE, safe='')}&client_id={mi_props.get('clientId')}"
        ctx.expect(t.request("GET", imds, {}), 400, "IMDS without the Metadata: true header -> 400")
        tok = t.request("GET", imds, {"Metadata": "true"})
        claims = jwt_claims(tok.get("access_token", ""))
        ctx.expect(tok, 200, "IMDS token for the identity: aud vault, oid = principalId, app-only",
                   lambda r: claims.get("aud", "").rstrip("/") == VAULT_RESOURCE and claims.get("oid") == mi_props.get("principalId"))
        mi_kv = harness.Api(ctx, tok.get("access_token"), kv_base)
        ctx.expect(mi_kv.get(f"/secrets/mi-{mk}{SECRETS_API}"), 200, "the managed identity reads the secret", lambda r: r.get("value") == "for the identity")
    else:
        ctx.gap("IMDS (http://169.254.169.254/metadata/identity/oauth2/token) is simulated but harness.WATCHED does not allow "
                "169.254.169.254, so the managed-identity token leg is not exercised (shared harness change needed)")
    ctx.expect(megan.delete(f"{rg}/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id-e2e-{mk}?api-version=2023-01-31"), (200, 204),
               "delete the identity")
    ctx.expect(graph.get(f"/servicePrincipals/{mi_props.get('principalId')}"), 404, "...and its service principal is removed from Entra ID")

    # ------------------------------------------------------------------ delete the resource group (long-running)
    gone = megan.delete(rg + RG_API)
    location = gone.headers.get("location", "")
    ctx.expect(gone, 202, "DELETE resource group -> 202 Accepted with Location (+ Retry-After)",
               lambda r: location.startswith(ARM) and r.headers.get("retry-after") is not None)
    ctx.expect(megan.get(location) if location else gone, (200, 204), "polling the Location -> done")
    ctx.expect(megan.get(rg + RG_API), 404, "the group is gone: 404 ResourceGroupNotFound", lambda r: r.error.get("code") == "ResourceGroupNotFound")
    ctx.expect(megan.get(st + ST_API), 404, "...and so are the resources in it")
    ctx.expect(kv_new.get(f"/secrets{SECRETS_API}"), 404, "...including the vault's data plane (VaultNotFound)")

    # ------------------------------------------------------------------ Azure CLI release metadata (packs/azure-cli.yaml)
    # The CLI asks for it at its first start with a fresh configuration folder: HEAD /cli, then the version line of
    # pyproject.toml (setup.py as the fallback) for azure-cli-core and azure-cli-telemetry, read with this regex.
    releases = ctx.anonymous("https://azcliprod.blob.core.windows.net")
    ctx.expect(releases.call("HEAD", "/cli"), 200, "Azure CLI release storage: HEAD /cli answers (the CLI's reachability check)")
    for package, file_name, key in (("azure-cli-core", "pyproject.toml", "version"), ("azure-cli-telemetry", "pyproject.toml", "version"),
                                    ("azure-cli-core", "setup.py", "VERSION")):
        found = releases.get(f"/cli/{package}/{file_name}")
        line = re.search(r'^{}\s*=\s*"(.+)"'.format(key), found.text, re.MULTILINE)
        ctx.expect(found, 200, f"Azure CLI release storage: {package}/{file_name} carries the line the CLI reads ({key} = \"x.y.z\")",
                   lambda r, line=line: bool(line) and re.fullmatch(r"\d+\.\d+\.\d+", line.group(1)) is not None)
    ctx.expect(releases.get("/cli/azure-cli-nothing/pyproject.toml"), 404, "Azure CLI release storage: an unknown package is 404 BlobNotFound",
               lambda r: r.error.get("code") == "BlobNotFound")
