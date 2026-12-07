// Static configuration of the agent chat. Everything here is public: the tenant id, the seeded public sample client
// (no secret; authorization code + PKCE) and the hosts of the simulated services.
export const config = Object.freeze({
  appName: 'Agent chat',
  tenantId: 'b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b',
  clientId: '3c6b9a0e-5d4f-4e2a-8b1c-7f9e0d2a4b6c',
  loginHost: 'login.microsoftonline.com',
  redirectPath: '/auth/callback',
  // Sign-in asks for the person's profile; every other service gets its own token from the refresh token.
  signInScopes: ['https://graph.microsoft.com/User.Read', 'openid', 'profile', 'offline_access'],
  resources: Object.freeze({
    powerPlatform: 'https://api.powerplatform.com/CopilotStudio.Copilots.Invoke', // environments + conversations
    powerApps: 'https://service.powerapps.com/user_impersonation',               // connections ("Connect")
    apiHub: 'https://apihub.azure.com/user_impersonation',                        // signing a connection in
  }),
  powerPlatformHost: 'api.powerplatform.com',
  powerAppsHost: 'api.powerapps.com',
  environmentsApiVersion: '2024-10-01',
  conversationApiVersion: '2022-03-01-preview',
  // The people offered on the sign-in screen: the personas of packs/seed.yaml.
  personas: Object.freeze([
    { id: '6e7b768e-07e2-4810-8459-485f84f8f204', displayName: 'Megan Bowen', userPrincipalName: 'megan@contoso.com', jobTitle: 'Marketing Manager' },
    { id: '87d349ed-44d7-43e1-9a83-5f2406dee5bd', displayName: 'Adele Vance', userPrincipalName: 'adele@contoso.com', jobTitle: 'Retail Manager' },
    { id: '4782e723-f4f4-4af3-a76e-25e3bab0d896', displayName: 'Alex Wilber', userPrincipalName: 'alex@contoso.com', jobTitle: 'Marketing Assistant' },
    { id: 'd4957c9d-869e-4364-830c-d0c95be72738', displayName: 'Diego Siciliani', userPrincipalName: 'diego@contoso.com', jobTitle: 'HR Manager' },
    { id: '626cbf8c-5dde-46b0-8385-9e40d64736fe', displayName: 'Lynne Robbins', userPrincipalName: 'lynne@contoso.com', jobTitle: 'Product Manager' },
    { id: 'c3b8a9d2-1e4f-4a6b-9c7d-2e5f8a1b3c4d', displayName: 'Lee Gu', userPrincipalName: 'leeg@contoso.com', jobTitle: 'IT Admin & Power Platform Developer' },
  ]),
});
