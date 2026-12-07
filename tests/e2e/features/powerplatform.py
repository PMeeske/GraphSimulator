"""Power Platform end to end: the lifecycle a client installer performs against Microsoft's cloud.

BAP admin environments, Power Platform API provisioning and licensing (billing policies, linked environments, the tenant
host's pay-as-you-go meters), the ARM calls around billing (resource group, provider registration), Dataverse (solution
import, agents, components, connection references, publish, dependencies, delete rules), Power Apps connections (secrets
never returned) and the connector runtime forwarding MCP calls to the custom connector's backend.

The backend is a stand-in MCP bridge served by this module on 127.0.0.1:47811; packs/powerapps.yaml declares the tunnel
https://bridge.e2e.test -> http://127.0.0.1:47811 (settings.outbound.tunnels), like a quick tunnel in front of the
user's local bridge. Tokens come from the simulated Entra ID (ROPC) for each resource, as `az account get-access-token
--resource <r>` does for the installer.
"""
import io
import json
import re
import secrets
import threading
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from harness import SUBSCRIPTION, TENANT, USERS, jwt_claims

NAME = "powerplatform"
TITLE = "Power Platform: environments, billing, Dataverse solutions, connections, connector runtime"

BAP = "https://api.bap.microsoft.com"
PPAPI = "https://api.powerplatform.com"
PA = "https://api.powerapps.com/providers/Microsoft.PowerApps"
ARM = "https://management.azure.com"
AZ_CLI = "04b07795-8ddb-461a-bbee-02f9e1bf7b46"
ENV_ADMIN = "/providers/Microsoft.BusinessAppPlatform/scopes/admin/environments"
DEFAULT_ENV = f"Default-{TENANT}"
BRIDGE_HOST, BRIDGE_PORT = "bridge.e2e.test", 47811

# The solution the installer imports (same layout as infra/copilot-studio/solution, rendered).
BOT_SCHEMA = "cr000_sampleknowledgebridge_e2e01"
CONNECTOR_NAME = "cr000_5Fsample-20knowledge-20bridge"
CONNECTOR_ID = "00000000-0000-4000-8000-00000000c001"
SOURCE_API_ID = "/providers/Microsoft.PowerApps/apis/shared_cr000-5fsample-20knowledge-20bridge-5f0000000000000001"
REF_NAME = f"{BOT_SCHEMA}.cr.shared_cr000-5fsampl.00000000000040008000000000000001"
OFFICE_REF = f"{BOT_SCHEMA}.cr.shared_office365.00000000-0000-4000-8000-00000000c002"
TOOL_SCHEMA = f"{BOT_SCHEMA}.tool.SampleKnowledgeBridge_s01"
FEEDBACK_SCHEMA = "Default_FeedbackCollectionBotSettings_e2e01"
SOLUTION = "SampleKnowledgeBridgeE2E"
INSTRUCTIONS = "Answer from the user's notes."


def solution_zip(bridge_host):
    """A Dataverse solution package: solution.xml, customizations.xml, [Content_Types].xml, the custom connector, the
    agent (bot.xml + configuration.json) and two components (the MCP tool and the feedback settings)."""
    openapi = {"swagger": "2.0", "info": {"title": "Sample Knowledge Bridge", "version": "1.0.0"}, "host": bridge_host,
               "basePath": "/", "schemes": ["https"],
               "paths": {"/mcp": {"post": {"responses": {"200": {"description": "Immediate Response"}},
                                           "x-ms-agentic-protocol": "mcp-streamable-1.0", "operationId": "InvokeServer"}}},
               "securityDefinitions": {"api_key": {"type": "apiKey", "in": "header", "name": "x-api-key"}},
               "security": [{"api_key": []}]}
    params = {"api_key": {"type": "securestring", "uiDefinition": {"displayName": "x-api-key", "description": "The API Key",
                                                                   "constraints": {"required": "true", "clearText": False}}}}
    config = {"$kind": "BotConfiguration", "agentSettings": {"$kind": "AgentSettings", "model": {"series": "gpt-6-sol"},
                                                             "instructions": {"segments": [{"value": INSTRUCTIONS}]},
                                                             "web": {"enableWebSearch": False}}}
    files = {
        "solution.xml": f"""<ImportExportXml version="9.2.26112.144" SolutionPackageVersion="9.2" languagecode="1033">
  <SolutionManifest>
    <UniqueName>{SOLUTION}</UniqueName>
    <LocalizedNames><LocalizedName description="Sample Knowledge Bridge (e2e)" languagecode="1033" /></LocalizedNames>
    <Version>1.0.0.3</Version>
    <Managed>0</Managed>
    <Publisher>
      <UniqueName>Cr00000</UniqueName>
      <LocalizedNames><LocalizedName description="CDS Default Publisher" languagecode="1033" /></LocalizedNames>
      <CustomizationPrefix>cr000</CustomizationPrefix>
      <CustomizationOptionValuePrefix>10000</CustomizationOptionValuePrefix>
    </Publisher>
    <RootComponents><RootComponent type="372" id="{{{CONNECTOR_ID}}}" schemaName="{CONNECTOR_NAME}" behavior="0" /></RootComponents>
  </SolutionManifest>
</ImportExportXml>""",
        "customizations.xml": f"""<ImportExportXml OrganizationVersion="9.2.26112.144">
  <Connectors>
    <Connector>
      <connectorid>{CONNECTOR_ID}</connectorid>
      <description>Search and read the user's notes.</description>
      <displayname>Sample Knowledge Bridge</displayname>
      <iconbrandcolor>#007ee5</iconbrandcolor>
      <name>{CONNECTOR_NAME}</name>
      <connectortype>1</connectortype>
      <openapidefinition>/Connector/{CONNECTOR_NAME}_openapidefinition.json</openapidefinition>
      <connectionparameters>/Connector/{CONNECTOR_NAME}_connectionparameters.json</connectionparameters>
    </Connector>
  </Connectors>
  <connectionreferences>
    <connectionreference connectionreferencelogicalname="{REF_NAME}">
      <connectionreferencedisplayname>{REF_NAME}</connectionreferencedisplayname>
      <connectorid>{SOURCE_API_ID}</connectorid>
      <customconnectorid>
        <connectorid>{CONNECTOR_ID}</connectorid>
      </customconnectorid>
      <iscustomizable>0</iscustomizable>
    </connectionreference>
    <connectionreference connectionreferencelogicalname="{OFFICE_REF}">
      <connectionreferencedisplayname>{OFFICE_REF}</connectionreferencedisplayname>
      <connectorid>/providers/Microsoft.PowerApps/apis/shared_office365</connectorid>
      <iscustomizable>0</iscustomizable>
    </connectionreference>
  </connectionreferences>
  <Languages><Language>1033</Language></Languages>
</ImportExportXml>""",
        "[Content_Types].xml": '<?xml version="1.0" encoding="utf-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
                               '<Default Extension="xml" ContentType="application/octet-stream" /></Types>',
        f"Connector/{CONNECTOR_NAME}_openapidefinition.json": json.dumps(openapi, separators=(",", ":")),
        f"Connector/{CONNECTOR_NAME}_connectionparameters.json": json.dumps(params),
        f"bots/{BOT_SCHEMA}/bot.xml": f"""<bot schemaname="{BOT_SCHEMA}">
  <authenticationmode>2</authenticationmode>
  <authenticationtrigger>1</authenticationtrigger>
  <language>1033</language>
  <name>Sample Knowledge Bridge</name>
  <runtimeprovider>0</runtimeprovider>
  <template>cliagent-1.0.0</template>
</bot>""",
        f"bots/{BOT_SCHEMA}/configuration.json": json.dumps(config, indent=2),
        f"botcomponents/{TOOL_SCHEMA}/botcomponent.xml": f"""<botcomponent schemaname="{TOOL_SCHEMA}">
  <componenttype>9</componenttype>
  <name>Sample Knowledge Bridge</name>
  <parentbotid><schemaname>{BOT_SCHEMA}</schemaname></parentbotid>
</botcomponent>""",
        f"botcomponents/{TOOL_SCHEMA}/data": f"kind: McpTool\nauthMode: Invoker\nconnectionReference: {REF_NAME}\n"
                                              f"connectorId: {SOURCE_API_ID}\noperationId: InvokeServer",
        f"botcomponents/{FEEDBACK_SCHEMA}/botcomponent.xml": f"""<botcomponent schemaname="{FEEDBACK_SCHEMA}">
  <componenttype>18</componenttype>
  <name>Feedback</name>
  <parentbotid><schemaname>{BOT_SCHEMA}</schemaname></parentbotid>
</botcomponent>""",
        f"botcomponents/{FEEDBACK_SCHEMA}/data": "kind: BotSettingsFeedback\nenabled: true",
    }
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w", zipfile.ZIP_DEFLATED) as archive:
        for name, text in files.items():
            archive.writestr(name, ("\ufeff" if name.endswith(".json") else "") + text)
    return buffer.getvalue()


class Bridge:
    """The custom connector's backend: an MCP endpoint that requires the api key, recording what reaches it."""

    def __init__(self, api_key):
        self.api_key, self.seen, self.server = api_key, [], None

    def start(self):
        bridge = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):  # quiet
                pass

            def do_POST(self):  # noqa: N802 - http.server API
                body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
                try:
                    message = json.loads(body or b"{}")
                except ValueError:
                    message = {}
                bridge.seen.append({"path": self.path, "host": self.headers.get("Host"), "proto": self.headers.get("X-Forwarded-Proto"),
                                    "keyOk": self.headers.get("x-api-key") == bridge.api_key, "method": message.get("method")})
                if self.path != "/mcp":
                    return self.reply(404, {"error": "not found"})
                if self.headers.get("x-api-key") != bridge.api_key:
                    return self.reply(401, {"error": "unauthorized"})
                if message.get("method") == "tools/list":
                    return self.reply(200, {"jsonrpc": "2.0", "id": message.get("id"), "result": {
                        "tools": [{"name": "notes_search"}, {"name": "notes_read"}], "_meta": {"bridge": "e2e"}}})
                return self.reply(400, {"jsonrpc": "2.0", "id": message.get("id"), "error": {"code": -32601, "message": "Method not found"}})

            def reply(self, status, payload):
                data = json.dumps(payload).encode()
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

        try:
            self.server = ThreadingHTTPServer(("127.0.0.1", BRIDGE_PORT), Handler)
        except OSError:
            return False
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        return True

    def stop(self):
        if self.server:
            self.server.shutdown()
            self.server.server_close()
            self.server = None


def expected_gateway_error(ctx, response):
    """A 502 from the connector runtime is the documented answer when the backend cannot be reached (not a simulator
    fault): keep it out of the suite-wide no-5xx check."""
    if ctx.transport.log and ctx.transport.log[-1][2] == 502 and response.status == 502:
        ctx.transport.log.pop()
    return response


def run(ctx):
    megan_id = USERS["megan"][0]
    bap = ctx.user("megan", ["user_impersonation"], base=BAP, resource="https://api.bap.microsoft.com")
    pp = ctx.user("megan", ["user_impersonation"], base=PPAPI, resource="https://api.powerplatform.com")
    pa = ctx.user("megan", ["user_impersonation"], base=PA, resource="https://service.powerapps.com")
    hub = ctx.user("megan", ["user_impersonation"], base="", resource="https://apihub.azure.com")
    arm = ctx.user("megan", ["user_impersonation"], base=ARM, resource="https://management.azure.com")
    adele_bap = ctx.user("adele", ["user_impersonation"], base=BAP, resource="https://api.bap.microsoft.com")
    adele_pp = ctx.user("adele", ["user_impersonation"], base=PPAPI, resource="https://api.powerplatform.com")
    adele_pa = ctx.user("adele", ["user_impersonation"], base=PA, resource="https://service.powerapps.com")

    # ------------------------------------------------------------------ tokens: one audience per service
    ctx.check("tokens carry each service's audience (BAP, Power Platform API, Power Apps, API hub) and user_impersonation",
              [bap.claims.get("aud"), pp.claims.get("aud"), pa.claims.get("aud"), hub.claims.get("aud")] ==
              ["https://api.bap.microsoft.com/", "https://api.powerplatform.com", "https://service.powerapps.com/", "https://apihub.azure.com"]
              and "user_impersonation" in bap.claims.get("scp", "") and bap.claims.get("oid") == megan_id,
              [bap.claims.get("aud"), pp.claims.get("aud"), pa.claims.get("aud"), hub.claims.get("aud")])
    cli = ctx.ropc("megan", [".default"], client=AZ_CLI, resource="https://api.bap.microsoft.com/")
    ctx.check("Azure CLI client: <resource>/.default token for BAP (az account get-access-token --resource)",
              jwt_claims(cli).get("aud") == "https://api.bap.microsoft.com/" and jwt_claims(cli).get("appid") == AZ_CLI, jwt_claims(cli))
    wrong = [
        ctx.anonymous(BAP).get(f"{ENV_ADMIN}?api-version=2021-04-01").status,
        type(bap)(ctx, pa.token, BAP).get(f"{ENV_ADMIN}?api-version=2021-04-01").status,
        type(pp)(ctx, bap.token, PPAPI).get("/licensing/billingPolicies?api-version=2022-03-01-preview").status,
        type(pa)(ctx, pp.token, PA).get("/apis/shared_office365?api-version=2016-11-01").status,
    ]
    ctx.check("no token or another service's token is refused (401) by BAP, Power Platform API and Power Apps", wrong == [401] * 4, wrong)

    # ------------------------------------------------------------------ BAP admin environments
    envs = ctx.expect(bap.get(f"{ENV_ADMIN}?api-version=2021-04-01&$expand=properties.linkedEnvironmentMetadata"), 200,
                      "BAP admin list: the default environment with its Dataverse instanceUrl",
                      lambda r: any(e["name"] == DEFAULT_ENV and e["properties"]["isDefault"]
                                    and e["properties"]["linkedEnvironmentMetadata"]["instanceUrl"].endswith(".crm.dynamics.com/") for e in r.value))
    if envs.status != 200:
        # Keep the rest of the lifecycle checkable when only the $expand option is refused (the failure above stays).
        envs = bap.get(f"{ENV_ADMIN}?api-version=2021-04-01")
    default_org = next((e["properties"]["linkedEnvironmentMetadata"]["instanceUrl"].rstrip("/") for e in envs.value if e["name"] == DEFAULT_ENV), None)
    ctx.expect(adele_bap.get(f"{ENV_ADMIN}?api-version=2021-04-01"), 403, "BAP admin scope refuses a user who is not a Power Platform admin",
               lambda r: r.error.get("code") == "Forbidden")
    ctx.expect(adele_bap.get("/providers/Microsoft.BusinessAppPlatform/environments?api-version=2021-04-01"), 200,
               "BAP user scope: a maker sees the default environment", lambda r: [e["name"] for e in r.value] == [DEFAULT_ENV])
    ctx.expect(bap.get(ENV_ADMIN), 400, "BAP without api-version: 400", lambda r: r.error.get("code") == "MissingApiVersionParameter")

    # ------------------------------------------------------------------ Power Platform API: provisioning
    ctx.expect(pp.get("/environmentmanagement/provisioning/locations?api-version=2024-10-01"), 200,
               "provisioning locations: macro-region tenant lists eu-efta", lambda r: r.get("locationSelectionMode") == "MacroRegion"
               and any(m["macroRegionId"] == "eu-efta" for m in r.get("macroRegions")) and any(l["name"] == "europe" for l in r.get("collection")))
    bad = pp.post("/environmentmanagement/provisioning/environments?api-version=2024-10-01",
                  {"displayName": "", "environmentSku": "Bogus", "databaseType": "CommonDataService", "location": "europe"})
    ctx.expect(bad, 400, "provisioning validation: ValidationResponse with field errors (name, SKU, location on a macro-region tenant, language, currency)",
               lambda r: {"displayName", "environmentSku", "location", "baseLanguageCode", "currencyCode"} <= set(r.get("errorDetail")["fieldErrors"]))
    ctx.expect(adele_pp.post("/environmentmanagement/provisioning/environments?api-version=2024-10-01",
                             {"displayName": "Adele Sandbox", "environmentSku": "Sandbox", "macroRegion": "eu-efta"}), 403,
               "a maker cannot provision a Sandbox environment (admins only)")
    env_name = f"Sample e2e {ctx.marker}"
    created = pp.post("/environmentmanagement/provisioning/environments?api-version=2024-10-01",
                      {"displayName": env_name, "environmentSku": "Developer", "databaseType": "CommonDataService", "macroRegion": "eu-efta",
                       "linkedEnvironmentMetadata": {"baseLanguageCode": 1033, "currency": {"code": "EUR"}}, "usedBy": {"id": megan_id}})
    ctx.expect(created, 202, "provision a Developer environment with Dataverse in eu-efta: 202 Accepted")
    listed = bap.get(f"{ENV_ADMIN}?api-version=2021-04-01&$expand=properties.linkedEnvironmentMetadata")
    if listed.status != 200:
        listed = bap.get(f"{ENV_ADMIN}?api-version=2021-04-01")
    env = next((e for e in listed.value if e["properties"]["displayName"] == env_name), None)
    env_id = env["name"] if env else ""
    org = (env or {}).get("properties", {}).get("linkedEnvironmentMetadata", {}).get("instanceUrl", "").rstrip("/")
    ctx.check("the environment appears in the BAP admin list: Succeeded, Developer, europe, created by the caller, Dataverse at a crm4 org URL",
              env and env["properties"]["provisioningState"] == "Succeeded" and env["properties"]["environmentSku"] == "Developer"
              and env["location"] == "europe" and env["properties"]["createdBy"]["id"] == megan_id
              and re.fullmatch(r"https://org[0-9a-f]{8}\.crm4\.dynamics\.com", org or ""), env)
    ctx.expect(bap.get(f"{ENV_ADMIN}/{env_id}?api-version=2021-04-01&$expand=properties.linkedEnvironmentMetadata"), 200,
               "BAP get environment by name", lambda r: r.get("name") == env_id)
    ctx.expect(pp.get("/environmentmanagement/environments?api-version=2024-10-01"), 200,
               "Power Platform API environment list includes it with its Dataverse url",
               lambda r: any(e["id"] == env_id and e["url"] == f"{org}/" and e["type"] == "Developer" for e in r.value))

    # ------------------------------------------------------------------ ARM around billing (packs/azure.yaml)
    rg = f"rg-sample-e2e-{ctx.marker}"
    arm_calls = [arm.get(f"/subscriptions/{SUBSCRIPTION}?api-version=2022-12-01"),
                 arm.get(f"/subscriptions/{SUBSCRIPTION}/providers/Microsoft.PowerPlatform?api-version=2021-04-01"),
                 arm.post(f"/subscriptions/{SUBSCRIPTION}/providers/Microsoft.PowerPlatform/register?api-version=2021-04-01")]
    ctx.check("ARM: subscription of the tenant, Microsoft.PowerPlatform provider state, register it",
              [r.status for r in arm_calls] == [200, 200, 200] and arm_calls[0].get("tenantId") == TENANT
              and arm_calls[1].get("namespace") == "Microsoft.PowerPlatform" and arm_calls[2].get("registrationState") in ("Registering", "Registered"), arm_calls)
    ctx.expect(arm.put(f"/subscriptions/{SUBSCRIPTION}/resourcegroups/{rg}?api-version=2021-04-01", {"location": "westeurope"}), (200, 201),
               "ARM: create the billing resource group")
    ctx.expect(arm.get(f"/subscriptions/{SUBSCRIPTION}/providers/Microsoft.Authorization/permissions?api-version=2022-04-01"), 200,
               "ARM: caller permissions on the subscription (Owner: *)", lambda r: any("*" in p.get("actions", []) for p in r.value))

    # ------------------------------------------------------------------ licensing: billing policy
    lic = "?api-version=2022-03-01-preview"
    plan = f"OkaPlan{ctx.marker}"
    ctx.expect(pp.post(f"/licensing/billingPolicies{lic}", {"name": f"{plan}x", "location": "europe", "status": "Enabled",
                                                           "billingInstrument": {"subscriptionId": SUBSCRIPTION, "resourceGroup": "rg-does-not-exist"}}),
               400, "billing policy in a missing resource group: 400 (validated in Azure)", lambda r: "ResourceGroupNotFound" in r.error.get("message", ""))
    policy = ctx.expect(pp.post(f"/licensing/billingPolicies{lic}", {"name": plan, "location": "europe", "status": "Enabled",
                                                                    "billingInstrument": {"subscriptionId": SUBSCRIPTION, "resourceGroup": rg}}),
                        201, "create billing policy: 201 BillingPolicyResponseModel",
                        lambda r: r.get("id") and r.get("status") == "Enabled" and r.get("location") == "europe"
                        and r.get("billingInstrument")["id"].endswith(f"/resourceGroups/{rg}/providers/Microsoft.PowerPlatform/accounts/{plan}"))
    policy_id = policy.get("id") or "missing"
    ctx.expect(arm.get(f"/subscriptions/{SUBSCRIPTION}/resourcegroups/{rg}/resources?api-version=2021-04-01"), 200,
               "the billing policy's Microsoft.PowerPlatform/accounts resource is in the resource group",
               lambda r: any(x.get("type") == "Microsoft.PowerPlatform/accounts" and x.get("name") == plan for x in r.value))
    reads = [pp.get(f"/licensing/billingPolicies{lic}"), pp.get(f"/licensing/billingPolicies/{policy_id}{lic}")]
    ctx.check("list and get the billing policy (BillingPolicyResponseModel; payGoEntitlements mirrors the tenant host, none yet)",
              [r.status for r in reads] == [200, 200] and [p["name"] for p in reads[0].value if p["id"] == policy_id] == [plan]
              and reads[1].get("name") == plan and reads[1].get("payGoEntitlements") == [], reads)
    ctx.expect(pp.post(f"/licensing/billingPolicies{lic}", {"name": plan, "location": "europe", "billingInstrument": {"subscriptionId": SUBSCRIPTION, "resourceGroup": rg}}),
               409, "a second policy with the same name: 409")
    ctx.expect(adele_pp.get(f"/licensing/billingPolicies{lic}"), 403, "billing policies are admin-only")
    linked = [pp.post(f"/licensing/billingPolicies/{policy_id}/environments/add{lic}", {"environmentIds": [env_id]}),
              pp.get(f"/licensing/billingPolicies/{policy_id}/environments{lic}")]
    ctx.check("link the environment to the billing policy (200) and list the linked environments",
              [r.status for r in linked] == [200, 200] and linked[1].value == [{"billingPolicyId": policy_id, "environmentId": env_id}], linked)

    hexid = TENANT.replace("-", "")
    tenant_url = f"https://{hexid[:-2]}.{hexid[-2:]}.tenant.api.powerplatform.com/licensing/BillingPolicies/{policy_id}?api-version=1"
    current = ctx.expect(pp.get(tenant_url), 200, "tenant host: payGoEntitlements and the linked environment ids",
                         lambda r: r.get("payGoEntitlements") == [] and r.get("environmentIds") == [env_id])
    body = dict(current.json or {}, environmentIds=[env_id],
                payGoEntitlements=[{"entitlementId": "MCSMessages", "productCategory": 8, "payAsYouGoState": True}, {"entitlementId": "Other", "productCategory": 99, "payAsYouGoState": False, "metadata": "keep"}])
    ctx.expect(pp.put(tenant_url, body), 200, "tenant host PUT switches the Copilot Studio meter on (full replacement, unknown fields kept)",
               lambda r: r.get("payGoEntitlements")[0]["payAsYouGoState"] is True and r.get("payGoEntitlements")[1].get("metadata") == "keep")
    ctx.expect(pp.get(f"/licensing/billingPolicies/{policy_id}{lic}"), 200, "the licensing GET reads the meter back (MCSMessages on)",
               lambda r: [e.get("entitlementId") for e in r.get("payGoEntitlements") or [] if e.get("payAsYouGoState")] == ["MCSMessages"])
    negatives = [pp.get(tenant_url.replace(hexid[:-2], "0" * 30)).status, pp.get(tenant_url.replace("api-version=1", "api-version=2022-03-01-preview")).status]
    ctx.check("tenant host: another tenant's host is 403, another api-version is 400", negatives == [403, 400], negatives)

    # ------------------------------------------------------------------ Dataverse
    dv = ctx.user("megan", ["user_impersonation"], base=f"{org}/api/data/v9.2", resource=org)
    who = ctx.expect(dv.get("/WhoAmI"), 200, "Dataverse token for the org URL audience; WhoAmI: the caller's systemuser and the organization",
                     lambda r: dv.claims.get("aud") == org and r.get("UserId")
                     and r.get("OrganizationId") == env["properties"]["linkedEnvironmentMetadata"]["resourceId"])
    privileges = dv.get(f"/systemusers({who.get('UserId')})/Microsoft.Dynamics.CRM.RetrieveUserPrivileges")
    ctx.expect(privileges, 200, "RetrieveUserPrivileges: the environment owner holds prvCreatebot",
               lambda r: "prvCreatebot" in [p["PrivilegeName"] for p in r.get("RolePrivileges")])
    foreign = [type(dv)(ctx, ctx.ropc("megan", ["user_impersonation"], resource=default_org), dv.base).get("/WhoAmI").status,
               ctx.anonymous(dv.base).get("/WhoAmI").status]
    ctx.check("a token for another organization, or none, is refused with 401", foreign == [401, 401], foreign)
    adele_dv = ctx.user("adele", ["user_impersonation"], base=f"{org}/api/data/v9.2", resource=org)
    ctx.expect(adele_dv.get("/bots"), 403, "a user who is not a member of the organization: 403 0x80072560",
               lambda r: r.error.get("code") == "0x80072560")

    import base64 as b64
    ctx.expect(dv.post("/ImportSolution", {"CustomizationFile": b64.b64encode(b"not a zip").decode(), "OverwriteUnmanagedCustomizations": True,
                                           "PublishWorkflows": True, "ImportJobId": "11111111-2222-4333-8444-555555555555"}),
               400, "ImportSolution with an invalid file: 400 0x80048060", lambda r: r.error.get("code") == "0x80048060")
    package = b64.b64encode(solution_zip(BRIDGE_HOST)).decode()
    job_id = "0c7c1d2e-3f40-4a5b-9c6d-7e8f9a0b1c2d"
    ctx.expect(dv.post("/ImportSolution", {"CustomizationFile": package, "OverwriteUnmanagedCustomizations": True, "PublishWorkflows": True,
                                           "ImportJobId": job_id}), 204, "ImportSolution: 204 No Content")
    job, solution = dv.get(f"/importjobs({job_id})"), dv.get(f"/solutions?$select=solutionid&$filter=uniquename eq '{SOLUTION}'")
    ctx.check("the import job completed and the solution row exists", job.status == 200 and job.get("progress") == 100
              and job.get("solutionname") == SOLUTION and solution.status == 200 and len(solution.value) == 1, [job, solution])
    connector = ctx.expect(dv.get(f"/connectors?$select=connectorid,openapidefinition,connectorinternalid&$filter=name eq '{CONNECTOR_NAME}'"), 200,
                           "custom connector row: the solution's connector id and OpenAPI definition",
                           lambda r: len(r.value) == 1 and r.value[0]["connectorid"] == CONNECTOR_ID
                           and json.loads(r.value[0]["openapidefinition"].lstrip("\ufeff"))["host"] == BRIDGE_HOST)
    api_name = (connector.value or [{}])[0].get("connectorinternalid", "")
    ref = ctx.expect(dv.get(f"/connectionreferences?$select=connectionreferenceid,connectionreferencelogicalname,connectionid,connectorid"
                            f"&$filter=connectionreferencelogicalname eq '{REF_NAME}'"), 200,
                     "connection reference: rewritten to this environment's connector (shared_…-5f{hash}), not bound yet",
                     lambda r: len(r.value) == 1 and r.value[0]["connectionid"] is None and r.value[0]["connectorid"] != SOURCE_API_ID
                     and re.fullmatch(r"/providers/Microsoft\.PowerApps/apis/shared_cr000-5fsample-20knowledge-20bridge-5f[0-9a-f]{16}", r.value[0]["connectorid"])
                     and r.value[0]["connectorid"].endswith(api_name))
    ref_row = (ref.value or [{}])[0]
    bot = ctx.expect(dv.get(f"/bots?$select=botid,name,configuration,synchronizationstatus,publishedon&$filter=schemaname eq '{BOT_SCHEMA}'"), 200,
                     "agent row: configuration from the package, published by the import",
                     lambda r: len(r.value) == 1 and json.loads(r.value[0]["configuration"].lstrip("\ufeff"))["agentSettings"]["instructions"]["segments"][0]["value"] == INSTRUCTIONS
                     and json.loads(r.value[0]["synchronizationstatus"])["lastFinishedPublishOperation"]["status"] == "Succeeded"
                     and json.loads(r.value[0]["synchronizationstatus"])["currentSynchronizationState"]["provisioningStatus"] == "Provisioned"
                     and r.value[0]["publishedon"])
    bot_row = (bot.value or [{}])[0]
    bot_id = bot_row.get("botid", "missing")
    first_publish = json.loads(bot_row.get("synchronizationstatus") or "{}").get("lastFinishedPublishOperation", {}).get("operationEnd")
    ctx.expect(dv.get(f"/botcomponents?$select=botcomponentid,schemaname,data,modifiedon&$filter=_parentbotid_value eq {bot_id}"), 200,
               "agent components by parent ($filter on a lookup with an unquoted GUID literal, as Dataverse requires)",
               lambda r: sorted(c["schemaname"] for c in r.value) == sorted([TOOL_SCHEMA, FEEDBACK_SCHEMA]))
    components = [c for c in dv.get("/botcomponents?$select=botcomponentid,schemaname,data,_parentbotid_value").value if c.get("_parentbotid_value") == bot_id]
    tool = next((c for c in components if c["schemaname"] == TOOL_SCHEMA), {})
    ctx.check("components carry _parentbotid_value (the agent) and the tool's YAML", len(components) == 2 and "kind: McpTool" in tool.get("data", ""), components)
    aligned = tool.get("data", "").replace(SOURCE_API_ID, ref_row.get("connectorid", ""))
    aligned_patch = dv.patch(f"/botcomponents({tool.get('botcomponentid')})", {"data": aligned})
    stale = dv.get(f"/botcomponents({tool.get('botcomponentid')})?$select=data,modifiedon")
    ctx.check("PATCH the tool YAML to the environment's connector (204): stored, and newer than the last publish (publish is stale)",
              aligned_patch.status == 204 and stale.get("data") == aligned and stale.get("modifiedon", "") >= (bot_row.get("publishedon") or "~"), [aligned_patch, stale])
    published = dv.post(f"/bots({bot_id})/Microsoft.Dynamics.CRM.PvaPublish", {})
    after = dv.get(f"/bots({bot_id})?$select=synchronizationstatus,publishedon")
    last = json.loads(after.get("synchronizationstatus") or "{}").get("lastFinishedPublishOperation", {})
    ctx.check("PvaPublish (namespace-qualified bound action): PvaPublishResponse and a newer successful publish",
              published.status == 200 and "PvaPublishResponse" in published.get("@odata.context", "") and last.get("status") == "Succeeded"
              and last.get("operationEnd", "") > (first_publish or "~"), [published, last, first_publish])
    deps = dv.get(f"/RetrieveDependenciesForDelete(ObjectId={bot_id},ComponentType=10231)")
    ctx.expect(deps, 200, "RetrieveDependenciesForDelete(agent): its two components block the delete",
               lambda r: sorted(d["dependentcomponentobjectid"] for d in r.value) == sorted(c["botcomponentid"] for c in components)
               and all(d["requiredcomponentobjectid"] == bot_id for d in r.value))
    blocked = dv.delete(f"/bots({bot_id})")
    ctx.expect(blocked, 400, "deleting an agent that has components: 400 0x8004F01F (referenced by 2 other components)",
               lambda r: r.error.get("code") == "0x8004F01F" and "referenced by 2 other components" in r.error.get("message", ""))
    ctx.expect(dv.get("/bots(0b1c2d3e-4f50-4a6b-8c7d-9e0f1a2b3c4d)"), 404, "missing row: 404 0x80040217 Entity 'bot' With Id = … Does Not Exist",
               lambda r: r.error.get("code") == "0x80040217" and "Does Not Exist" in r.error.get("message", ""))
    adele_default = ctx.user("adele", ["user_impersonation"], base=f"{default_org}/api/data/v9.2", resource=default_org)
    # Every user is an Environment Maker in the default environment and may build there
    # (settings.dataverse.defaultEnvironmentUsersCanCustomize); in Megan's own environment Adele is no member at all.
    adele_who = adele_default.get("/WhoAmI").get("UserId") or "missing"
    adele_rights = adele_default.get(f"/systemusers({adele_who})/Microsoft.Dynamics.CRM.RetrieveUserPrivileges")
    ctx.check("a maker in the default environment holds prvCreatebot and prvImportCustomization (Basic User + Environment Maker)",
              {"prvCreatebot", "prvImportCustomization"} <= {p.get("PrivilegeName") for p in adele_rights.get("RolePrivileges") or []}, adele_rights)
    ctx.expect(adele_default.delete(f"/bots({bot_id})"), 404,
               "a maker's write in the default environment passes the privilege check: another organization's agent is 404 there, not 403",
               lambda r: r.error.get("code") == "0x80040217")

    # ------------------------------------------------------------------ Power Apps: the custom connector and its connection
    q = f"?api-version=2016-11-01&$filter=environment eq '{env_id}'"
    meta = ctx.expect(pa.get(f"/apis/{api_name}{q}"), 200, "Power Apps knows the imported connector in its environment: primaryRuntimeUrl on azure-apim.net",
                      lambda r: r.get("properties")["isCustomApi"] is True
                      and r.get("properties")["primaryRuntimeUrl"] == f"https://europe-002.azure-apim.net/apim/{api_name[len('shared_'):]}")
    ctx.expect(pa.get(f"/apis/{api_name}?api-version=2016-11-01&$filter=environment eq '{DEFAULT_ENV}'"), 404,
               "the custom connector does not exist in another environment")
    api_key = secrets.token_urlsafe(32)
    conn_name = secrets.token_hex(16)
    conn_url = f"/apis/{api_name}/connections/{conn_name}{q}"
    conn_body = {"properties": {"displayName": "Sample bridge", "environment": {"id": f"/providers/Microsoft.PowerApps/environments/{env_id}", "name": env_id},
                                "connectionParameters": {"api_key": api_key}}}
    ctx.expect(pa.put(f"/apis/{api_name}/connections/{secrets.token_hex(16)}{q}", {"properties": {"environment": {"name": env_id}, "connectionParameters": {}}}),
               400, "a connection without the required api_key: 400")
    made = ctx.expect(pa.put(conn_url, conn_body), 201, "create the connection (PUT): 201, Connected, the key is not echoed",
                      lambda r: r.get("properties")["statuses"] == [{"status": "Connected"}] and api_key not in r.text)
    one = ctx.expect(pa.get(conn_url), 200, "read the connection: secure parameters are never returned",
                     lambda r: r.get("name") == conn_name and api_key not in r.text and r.get("properties")["connectionParameters"] == {})
    lists = [pa.get(f"/apis/{api_name}/connections{q}"),
             pa.get(f"/scopes/admin/environments/{env_id}/connections?api-version=2016-11-01&$filter=connectorName eq '{api_name}'"),
             pa.get(f"/environments/{env_id}/connections?api-version=2016-11-01&$filter=apiId eq '/providers/Microsoft.PowerApps/apis/{api_name}'")]
    ctx.check("connection lists (per connector, admin per environment, per environment by apiId) find it without the key",
              all(r.status == 200 and [c["name"] for c in r.value] == [conn_name] and api_key not in r.text for r in lists), lists)
    ctx.expect(adele_pa.get(f"/apis/{api_name}/connections/{conn_name}?api-version=2016-11-01&$filter=environment eq '{env_id}'"), 403,
               "another user cannot read the connection's environment or connection")
    office = pa.put(f"/apis/shared_office365/connections/shared-office365-{secrets.token_hex(8)}{q}",
                    {"properties": {"environment": {"id": f"/providers/Microsoft.PowerApps/environments/{env_id}", "name": env_id}, "connectionParameters": {}}})
    consent = pa.post(f"{office.get('id', '')}/getConsentLink?api-version=2020-06-01&$filter=environment eq '{env_id}'".replace(
        "/providers/Microsoft.PowerApps", "", 1), {"redirectUrl": "https://global.consent.azure-apim.net/redirect/office365"})
    ctx.check("an OAuth connector's connection waits for consent; getConsentLink returns the sign-in link",
              office.status == 201 and office.get("properties")["statuses"][0]["status"] == "Error" and consent.status == 200
              and consent.get("consentLink", "").startswith("https://global.consent.azure-apim.net/login"), [office, consent])
    bind = [dv.patch(f"/connectionreferences({ref_row.get('connectionreferenceid')})", {"connectionid": conn_name}),
            dv.get(f"/connectionreferences({ref_row.get('connectionreferenceid')})?$select=connectionid")]
    ctx.check("bind the connection reference to the connection (204) and read the binding back",
              [r.status for r in bind] == [204, 200] and bind[1].get("connectionid") == conn_name, bind)

    # ------------------------------------------------------------------ connector runtime → the bridge (through the tunnel)
    runtime = (meta.get("properties") or {}).get("primaryRuntimeUrl", "").rstrip("/") + "/"
    mcp = {"jsonrpc": "2.0", "id": 1, "method": "tools/list"}
    bridge = Bridge(api_key)
    if not bridge.start():
        ctx.gap(f"127.0.0.1:{BRIDGE_PORT} is in use: the connector runtime forwarding checks were skipped")
    else:
        try:
            answer = hub.post(f"{runtime}{conn_name}/mcp", mcp, headers={"Accept": "application/json, text/event-stream"})
            ctx.expect(answer, 200, "runtime: tools/list through the connection reaches the bridge and the answer is passed through (incl. _meta)",
                       lambda r: [t["name"] for t in r.get("result")["tools"]] == ["notes_search", "notes_read"]
                       and r.get("result")["_meta"] == {"bridge": "e2e"})
            seen = bridge.seen[-1] if bridge.seen else {}
            ctx.check("the bridge received the stored key in x-api-key, at /mcp, for the public host over https",
                      seen.get("keyOk") and seen.get("path") == "/mcp" and seen.get("host") == BRIDGE_HOST and seen.get("proto") == "https", seen)
            ctx.expect(hub.post(f"{runtime}{conn_name}/mcp", {"jsonrpc": "2.0", "id": 2, "method": "nope"}), 400,
                       "runtime passes the backend's own error status and body through", lambda r: r.get("error")["code"] == -32601)
            replaced = pa.put(conn_url, {"properties": {"displayName": "Sample bridge", "connectionParameters": {"api_key": "wrong"}}})
            refused = hub.post(f"{runtime}{conn_name}/mcp", mcp)
            ctx.check("replace the connection's key (PUT on an existing connection: 200); the bridge's 401 for the wrong key is passed through",
                      replaced.status == 200 and refused.status == 401, [replaced, refused])
            pa.put(conn_url, {"properties": {"connectionParameters": {"api_key": api_key}}})
            ctx.expect(hub.post(f"{runtime}{secrets.token_hex(16)}/mcp", mcp), 404, "runtime: unknown connection → 404")
            ctx.expect(type(hub)(ctx, pa.token, "").post(f"{runtime}{conn_name}/mcp", mcp), 401, "runtime refuses a token for another audience")
            definition = json.loads((connector.value or [{}])[0].get("openapidefinition", "{}").lstrip("\ufeff"))
            moved = dict(definition, host="unreachable.e2e.test")
            moved_patch = dv.patch(f"/connectors({CONNECTOR_ID})", {"openapidefinition": json.dumps(moved)})
            down = expected_gateway_error(ctx, hub.post(f"{runtime}{conn_name}/mcp", mcp))
            ctx.check("connector pointed (PATCH 204) at a host that is not reachable: the runtime answers 502 NoResponse",
                      moved_patch.status == 204 and down.status == 502 and down.error.get("code") == "NoResponse", [moved_patch, down])
            dv.patch(f"/connectors({CONNECTOR_ID})", {"openapidefinition": json.dumps(definition)})
            ctx.expect(hub.post(f"{runtime}{conn_name}/mcp", mcp), 200, "connector pointed back at the tunnel host: 200 again")
        finally:
            bridge.stop()
        closed = expected_gateway_error(ctx, hub.post(f"{runtime}{conn_name}/mcp", mcp))
        ctx.expect(closed, 502, "runtime: tunnel up but the local bridge stopped → 502")

    # ------------------------------------------------------------------ teardown, as the installer's uninstall does
    for component in components:
        dv.delete(f"/botcomponents({component['botcomponentid']})")
    deleted = [dv.delete(f"/bots({bot_id})").status, dv.delete(f"/bots({bot_id})").status]
    ctx.check("delete the agent once its components are gone (204); again: 404", deleted == [204, 404], deleted)
    refs = dv.get("/connectionreferences?$select=connectionreferencelogicalname").value
    ctx.check("deleting the agent removed the connection references it owned", [r for r in refs if r["connectionreferencelogicalname"].startswith(BOT_SCHEMA + ".")] == [], refs)
    gone_conn = [pa.delete(conn_url).status, hub.post(f"{runtime}{conn_name}/mcp", mcp).status]
    ctx.check("delete the connection (200); the runtime no longer knows it (404)", gone_conn == [200, 404], gone_conn)
    unlinked = [pp.post(f"/licensing/billingPolicies/{policy_id}/environments/remove{lic}", {"environmentIds": [env_id]}), pp.get(tenant_url)]
    ctx.check("unlink the environment (200); the tenant host reflects it", unlinked[0].status == 200 and unlinked[1].status == 200
              and unlinked[1].get("environmentIds") == [], unlinked)
    ctx.expect(bap.delete(f"{ENV_ADMIN}/{env_id}?api-version=2021-04-01"), 202, "BAP delete environment: 202 Accepted")
    gone = [bap.get(f"{ENV_ADMIN}/{env_id}?api-version=2021-04-01").status, dv.get("/WhoAmI").status]
    ctx.check("the environment and its Dataverse organization are gone (404)", gone == [404, 404], gone)
    removed = pp.delete(f"/licensing/billingPolicies/{policy_id}{lic}")
    ctx.check("delete the billing policy (204): the policy and its Azure account resource are gone",
              removed.status == 204 and pp.get(f"/licensing/billingPolicies/{policy_id}{lic}").status == 404
              and not [x for x in arm.get(f"/subscriptions/{SUBSCRIPTION}/resourcegroups/{rg}/resources?api-version=2021-04-01").value
                       if x.get("type") == "Microsoft.PowerPlatform/accounts"])
    arm.delete(f"/subscriptions/{SUBSCRIPTION}/resourcegroups/{rg}?api-version=2021-04-01")
