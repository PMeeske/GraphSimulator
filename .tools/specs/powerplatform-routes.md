# Power Platform / Dataverse surface used by a client installer (infra engine)

Source: the app's own offline infra tests, with their fake tenant instrumented to record every request
(16 test files, 6062 requests). Counts are occurrences in that run. Shapes come from the app and its fake tenant;
Microsoft documentation is authoritative where they differ (the fake encodes the app authors' understanding).

## Token audiences (requested via `az account get-access-token --resource <r>`)

- `https://management.azure.com/` (ARM)
- `https://api.bap.microsoft.com/` (BAP admin environments)
- `https://api.powerplatform.com` (environment provisioning, licensing/billing policies, tenant host)
- `https://service.powerapps.com/` (api.powerapps.com connections/apis)
- `https://apihub.azure.com` (connector runtime invoke)
- `https://{org}.crm[N].dynamics.com` (Dataverse Web API, the org URL itself)

## Routes

- `GET https://api.bap.microsoft.com/providers/Microsoft.BusinessAppPlatform/scopes/admin/environments` x318 — query: `?api-version=2021-04-01&$expand=properties.linkedEnvironmentMetadata`
- `GET https://api.powerplatform.com/licensing/billingPolicies` x223 — query: `?api-version=2022-03-01-preview`
- `GET https://management.azure.com/subscriptions/{id}/resourcegroups/{rg}` x193 — query: `?api-version=2021-04-01`
- `GET https://{tenant}.tenant.api.powerplatform.com/licensing/BillingPolicies/{id}` x67 — query: `?api-version=1`
- `PUT https://{tenant}.tenant.api.powerplatform.com/licensing/BillingPolicies/{id}` x66 — query: `?api-version=1`
  - body sample: `{"id":"policy-id","name":"ExistingPlan01","payGoEntitlements":[{"entitlementId":"OtherProduct","productCategory":99,"payAsYouGoState":true,"metadata":"preserve"},{"entitlementId":"DisabledProduct","productCategory":88,"payAsYouGoState":false},{"entitlementId":"MCSMessages","productCategory":8,"payAsYouGoState":true}],"linked":["existing-id"],"environmentIds":["existing-id"]}`
- `GET https://api.powerplatform.com/licensing/billingPolicies/{id}` x205 — query: `?api-version=2022-03-01-preview`
- `GET https://management.azure.com/subscriptions/{id}` x172 — query: `?api-version=2022-12-01`
- `GET https://{org}.crm[N].dynamics.com/api/data/v9.2/connectionreferences` x825 — query: `?$select=connectionreferenceid,connectionreferencelogicalname,connectionid,connectorid&$filter=connectionreferencelogicalname%20eq%20'…'`
- `GET https://management.azure.com/subscriptions/{id}/providers/Microsoft.PowerPlatform` x249 — query: `?api-version=2021-04-01`
- `POST https://management.azure.com/subscriptions/{id}/providers/Microsoft.PowerPlatform/register` x64 — query: `?api-version=2021-04-01`
- `PUT https://management.azure.com/subscriptions/{id}/resourcegroups/{rg}` x63 — query: `?api-version=2021-04-01`
  - body sample: `{"location":"westeurope"}`
- `POST https://api.powerplatform.com/environmentmanagement/provisioning/environments` x64 — query: `?api-version=2024-10-01`
  - body sample: `{"displayName":"Test Env","environmentSku":"Developer","databaseType":"CommonDataService","macroRegion":"eu-efta","linkedEnvironmentMetadata":{"baseLanguageCode":1033,"currency":{"code":"EUR"}},"usedBy":{"id":"user-oid"}}`
- `POST https://api.powerplatform.com/licensing/billingPolicies` x62 — query: `?api-version=2022-03-01-preview`
  - body sample: `{"name":"TestPlanPayg01","location":"switzerland","status":"Enabled","billingInstrument":{"subscriptionId":"00000000-0000-4000-8000-000000000001","resourceGroup":"rg-test"}}`
- `GET https://api.powerplatform.com/licensing/billingPolicies/{id}/environments` x266 — query: `?api-version=2022-03-01-preview`
- `POST https://api.powerplatform.com/licensing/billingPolicies/{id}/environments/add` x62 — query: `?api-version=2022-03-01-preview`
  - body sample: `{"environmentIds":["aceee896-abbd-4d8e-b85a-c28099738843"]}`
- `GET https://{org}.crm[N].dynamics.com/api/data/v9.2/bots` x752 — query: `?$select=botid,name,configuration,synchronizationstatus,publishedon&$filter=schemaname%20eq%20'…'`
- `GET https://{org}.crm[N].dynamics.com/api/data/v9.2/connectors` x323 — query: `?$select=connectorid,openapidefinition&$filter=name%20eq%20'…'`
- `GET https://{org}.crm[N].dynamics.com/api/data/v9.2/solutions` x2 — query: `?$select=solutionid&$filter=uniquename%20eq%20'…'`
- `POST https://{org}.crm[N].dynamics.com/api/data/v9.2/ImportSolution` x64
  - body sample: `{"OverwriteUnmanagedCustomizations":true,"PublishWorkflows":true,"CustomizationFile":"UEsDBBQAAAgIAAAAIQBmmojbbAEAALUFAAATAAAAW0NvbnRlbnRfVHlwZXNdLnhtbMWUQWvbQBBG/4rYu7VyTEIolkOTxqGk1C5tndzEaHckb7w7o+5ObDm/vqhOb72EBnT/eO/BwMyv+uCzPcbkmEo1zQuVIRm2jtpSPUszuVRXi/mPY4cp64OnVKqtSPdB62S2GCDl3CH1wTccA0jKOba6A7ODFvVZUVxowyRIMpGBoRbzT9jAs5fsthekk7YPXmU3p92gKhV0nXcGxDFpNoIySRIRgsr0PwlPiek/EWtq30JY7TFGZzFbQ5SvELBUumYxHDomJEn61VEtEW0NZnfD3qMZaNcs31HEUZuq+28vYT3TFgTeV29iMy0qrpOzDmhHfPBoW6yjsy1WzerX+bLIhdnnH60F4Ynlzayq7cWoLUtHtnEek6OGvcVYdT/vRi26QzHgkSzEvcMDN7gfCJtZdXzajF2GAZwfWuoHP3ZLOHaRh9ttzqrl4+WoOV9cErMFSdXjYTpqyep1c/93c33atJ+LN3fpP3948RtQSwMEFAAACAgAAAAhAHAQDrPOAQAA+AkAAC4AAABBc3NldHMvYm90Y29tcG9uZW`
- `GET https://{org}.crm[N].dynamics.com/api/data/v9.2/botcomponents` x443 — query: `?$select=botcomponentid,schemaname,data,modifiedon&$filter=_parentbotid_value%20eq%20{id}`
- `PATCH https://{org}.crm[N].dynamics.com/api/data/v9.2/botcomponents({key})` x63
  - body sample: `{"data":"kind: McpTool\nauthMode: Invoker\nconnectionReference: cr000_sampleknowledgebridge_spec01.cr.shared_cr000-5fsampl.00000000000040008000000000000001\nconnectorId: /providers/Microsoft.PowerApps/apis/shared_cr000-5f5fsample-20knowledge-20bridge-5f97e20dcd-b6b\noperationId: InvokeServer"}`
- `GET https://api.powerapps.com/providers/Microsoft.PowerApps/apis/{apiName}/connections` x572 — query: `?api-version=2016-11-01&$filter=environment%20eq%20'…'`
- `PUT https://api.powerapps.com/providers/Microsoft.PowerApps/apis/{apiName}/connections/{connectionName}` x68 — query: `?api-version=2016-11-01&$filter=environment%20eq%20'…'`
  - body sample: `{"properties":{"displayName":"Test connection","environment":{"id":"/providers/Microsoft.PowerApps/environments/aceee896-abbd-4d8e-b85a-c28099738843","name":"aceee896-abbd-4d8e-b85a-c28099738843"},"connectionParameters":{"api_key":"kkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkkk"}}}`
- `PATCH https://{org}.crm[N].dynamics.com/api/data/v9.2/connectionreferences({key})` x67
  - body sample: `{"connectionid":"a60ff618ea7f4eac95e8ead1daeb4111"}`
- `POST https://{org}.crm[N].dynamics.com/api/data/v9.2/bots({key})/Microsoft.Dynamics.CRM.PvaPublish` x64
  - body sample: `{}`
- `GET https://api.powerapps.com/providers/Microsoft.PowerApps/apis/{apiName}` x163 — query: `?api-version=2016-11-01&$filter=environment%20eq%20'…'`
- `POST https://{runtime host from primaryRuntimeUrl}/connectors/runtime/invoke/scalegroups/switzerland/shards/16/apis/{apiName}/connections/{connectionName}/mcp` x141
  - body sample: `{"jsonrpc":"2.0","id":1,"method":"tools/list"}`
- `GET https://api.powerapps.com/providers/Microsoft.PowerApps/apis/{apiName}/connections/{connectionName}` x10 — query: `?api-version=2016-11-01&$filter=environment%20eq%20'…'`
- `GET https://api.powerapps.com/providers/Microsoft.PowerApps/scopes/admin/environments/{id}/connections` x11 — query: `?api-version=2016-11-01&$filter=connectorName%20eq%20'…'`
- `GET https://api.powerapps.com/providers/Microsoft.PowerApps/environments/{id}/connections` x11 — query: `?api-version=2016-11-01&$filter=apiId%20eq%20'…'`
- `GET https://{org}.crm[N].dynamics.com/api/data/v9.2/RetrieveDependenciesForDelete(ObjectId=…,ComponentType=…)` x27
- `GET https://management.azure.com/subscriptions/{id}/providers/Microsoft.Authorization/permissions` x11 — query: `?api-version=2022-04-01`
- `PATCH https://{org}.crm[N].dynamics.com/api/data/v9.2/connectors({key})` x1
  - body sample: `{"openapidefinition":"{\"host\":\"127.0.0.1\"}"}`
- `DELETE https://api.powerapps.com/providers/Microsoft.PowerApps/apis/{apiName}/connections/{connectionName}` x3 — query: `?api-version=2016-11-01&$filter=environment%20eq%20'…'`

## Behaviours the app depends on (from its fake tenant; verify against docs)

- ImportSolution (body `{CustomizationFile: base64 zip, OverwriteUnmanagedCustomizations, PublishWorkflows, ImportJobId}`) creates/updates connectors (from `Connector/<name>_openapidefinition.json`), connectionreferences (from customizations.xml `connectionreferencelogicalname`), bots (`bots/<schema>/bot.xml`, configuration.json) and botcomponents (`botcomponents/<schema>/data`), and auto-publishes the bot.
- `bots(<id>)/Microsoft.Dynamics.CRM.PvaPublish` sets `synchronizationstatus` (JSON string: lastFinishedPublishOperation.status Succeeded, currentSynchronizationState) and `publishedon`.
- A later botcomponent PATCH makes the publish stale (modifiedon > publishedon).
- Deleting a bot that still has components → 400 `0x8004f01f` ("... cannot be deleted because it is referenced by N other components ... RetrieveDependenciesForDelete"); deleting a bot also removes the connection references it owns.
- Missing row → 404 `0x80040217` "Entity 'x' With Id = … Does Not Exist".
- Dataverse privilege denial → 403 `0x80040220` "Principal user (Id=…) is missing prvCreateBot privilege …".
- BAP DELETE environment → 202; environment may linger as provisioningState Deleting.
- Power Platform environment provisioning POST → 202; environment appears in BAP admin list with linkedEnvironmentMetadata.instanceUrl = Dataverse org URL.
- Billing policies: POST create → 201; environments/add|remove → 202; tenant host GET/PUT BillingPolicies/{id}?api-version=1 carries payGoEntitlements + environmentIds.
- Power Apps connections: PUT creates (connectionParameters.api_key is stored but NEVER returned); GET list/by id; DELETE; admin list by connectorName filter; env list by apiId filter; `apis/{apiName}` returns properties.primaryRuntimeUrl; POST getConsentLink.
- Connector runtime: `POST {primaryRuntimeUrl}{connectionName}/mcp` (token audience apihub.azure.com) forwards to the custom connector backend (host/basePath from its OpenAPI definition) adding the stored api key header (`x-api-key`); unknown connection → 404; unreachable backend → 502; the backend answer is passed through.
- ARM: GET subscription, GET/POST providers/Microsoft.PowerPlatform(/register), GET/PUT resourcegroups, GET resourcegroups/{rg}/resources, GET providers/Microsoft.Authorization/permissions.
