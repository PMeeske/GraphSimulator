// Static configuration of the team chat test client (a stand-in for a Microsoft Teams client). Everything here is public: tenant id, the seeded public sample
// client (no secret; auth code + PKCE) and the delegated scopes accepted by packs/graph/teams.yaml.
const graphScopes = [
  'User.Read', // GET /me
  'User.ReadBasic.All', // GET /users (people picker, display names)
  'Chat.ReadWrite', // list chats, read messages, members
  'Chat.Create', // POST /chats
  'ChatMessage.Send', // POST /chats/{id}/messages
  'Team.ReadBasic.All', // GET /me/joinedTeams, /teams/{id}/members
  'Channel.ReadBasic.All', // GET /teams/{id}/channels
  'ChannelMessage.Read.All', // GET channel messages + replies
  'ChannelMessage.Send', // POST channel messages + replies
  'Presence.Read.All', // presence of other users
  'Presence.ReadWrite', // set my own presence
  'TeamsAppInstallation.ReadForChat', // bots installed in a chat (@mention targets)
  'TeamsAppInstallation.ReadForTeam', // bots installed in a team (@mention targets)
];

export const config = Object.freeze({
  appName: 'Team chat',
  tenantId: 'b4c1e8a2-6f3d-4e5a-9c7b-2d8f1a0e3c5b',
  clientId: '3c6b9a0e-5d4f-4e2a-8b1c-7f9e0d2a4b6c',
  graphHost: 'graph.microsoft.com',
  graphVersion: 'v1.0',
  loginHost: 'login.microsoftonline.com',
  redirectPath: '/auth/callback',
  scopes: graphScopes.map((s) => `https://graph.microsoft.com/${s}`).concat(['openid', 'profile', 'offline_access']),
  poll: Object.freeze({
    chatListMs: 5000,
    conversationMs: 3000,
    channelMs: 4000,
    presenceMs: 15000,
    hiddenMs: 30000, // while the tab is hidden
  }),
  // The people offered on the sign-in screen: the personas of packs/seed.yaml. The directory cannot be read before
  // sign-in (GET /users without a token is a 401).
  personas: Object.freeze([
    { id: '6e7b768e-07e2-4810-8459-485f84f8f204', displayName: 'Megan Bowen', userPrincipalName: 'megan@contoso.com', jobTitle: 'Marketing Manager' },
    { id: '87d349ed-44d7-43e1-9a83-5f2406dee5bd', displayName: 'Adele Vance', userPrincipalName: 'adele@contoso.com', jobTitle: 'Retail Manager' },
    { id: '4782e723-f4f4-4af3-a76e-25e3bab0d896', displayName: 'Alex Wilber', userPrincipalName: 'alex@contoso.com', jobTitle: 'Marketing Assistant' },
    { id: 'd4957c9d-869e-4364-830c-d0c95be72738', displayName: 'Diego Siciliani', userPrincipalName: 'diego@contoso.com', jobTitle: 'HR Manager' },
    { id: '626cbf8c-5dde-46b0-8385-9e40d64736fe', displayName: 'Lynne Robbins', userPrincipalName: 'lynne@contoso.com', jobTitle: 'Product Manager' },
    { id: 'c3b8a9d2-1e4f-4a6b-9c7d-2e5f8a1b3c4d', displayName: 'Lee Gu', userPrincipalName: 'leeg@contoso.com', jobTitle: 'IT Admin & Power Platform Developer' },
  ]),
});
