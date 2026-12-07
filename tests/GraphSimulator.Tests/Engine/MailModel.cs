namespace GraphSimulator.Tests.Engine;

/// <summary>A compact mail model whose business logic is written in DSL (YAML lists and/or pipe strings).</summary>
internal static class MailModel
{
    /// <summary>sendMail as a YAML step list.</summary>
    public const string SendMailAsList = """
                      - let:
                          msg: ${body.message}
                      - validate: msg ne null
                        status: 400
                        code: ErrorInvalidRequest
                        message: message is required
                      - create:
                          in: /users/${owner.id}/mailFolders/sentitems/messages
                          value: ${merge(msg, object('isDraft', false))}
                        as: sent
                      - foreach: msg.toRecipients
                        as: r
                        do:
                          - let:
                              target: ${lookup('/users', 'mail', r.emailAddress.address)}
                          - create:
                              in: /users/${target.id}/mailFolders/inbox/messages
                              value: ${merge(msg, object('isDraft', false, 'from', object('emailAddress', object('address', owner.mail))))}
                            when: target ne null
        """;

    /// <summary>The same sendMail logic in pipe form (mixed with one structural foreach).</summary>
    public const string SendMailAsPipe = """
                      - "let(msg=body.message) | validate(msg ne null, status=400, code='ErrorInvalidRequest', message='message is required')"
                      - "create(in='/users/${owner.id}/mailFolders/sentitems/messages', value=merge(msg, object('isDraft', false)), as='sent')"
                      - foreach: msg.toRecipients
                        as: r
                        do: "let(target=lookup('/users', 'mail', r.emailAddress.address)) | create(in='/users/${target.id}/mailFolders/inbox/messages', value=merge(msg, object('isDraft', false, 'from', object('emailAddress', object('address', owner.mail)))), when=target ne null)"
        """;

    public static string Yaml(string sendMailSteps) => Template.Replace("__SENDMAIL__", sendMailSteps.TrimEnd(), StringComparison.Ordinal);

    private const string Template = """
        tenant:
          id: 11111111-1111-1111-1111-111111111111
        settings:
          auth:
            requireToken: true
        permissions:
          users:
            read: { self: [User.Read, User.ReadBasic.All, User.Read.All], other: [User.ReadBasic.All, User.Read.All], app: [User.Read.All] }
          mail:
            read: { self: [Mail.Read, Mail.ReadWrite], other: [Mail.Read.Shared], app: [Mail.Read] }
            write: { self: [Mail.ReadWrite], other: [Mail.ReadWrite.Shared], app: [Mail.ReadWrite] }
            send: { self: [Mail.Send], app: [Mail.Send] }
        types:
          user:
            principal: true
            odataType: '#microsoft.graph.user'
            properties:
              id: string readOnly
              displayName: string
              mail: string
              userPrincipalName: string
          mailFolder:
            odataType: '#microsoft.graph.mailFolder'
            properties:
              id: string readOnly
              displayName: string
              wellKnownName: string readOnly
          message:
            odataType: '#microsoft.graph.message'
            idFormat: message
            properties:
              id: string readOnly
              subject: string
              importance: { type: string, enum: [low, normal, high] }
              isDraft: boolean readOnly
              isRead: boolean
              parentFolderId: string readOnly
              createdDateTime: datetime readOnly
              body: object
              toRecipients: array
              from: object
            defaults:
              createdDateTime: ${now()}
              isDraft: true
              isRead: false
              importance: normal
            hooks:
              beforeCreate: "validate(input.subject ne null, status=400, code='ErrorInvalidRequest', message='subject is required')"
        services:
          graph:
            hosts: [graph.microsoft.com]
            versions: [v1.0, beta]
            audiences: [https://graph.microsoft.com]
            resources:
              me:
                alias: /users/${caller.oid}
                delegatedOnly: true
              users:
                collection: user
                permissions: users
                children:
                  mailFolders:
                    collection: mailFolder
                    permissions: mail
                    keys: [id, wellKnownName]
                    children:
                      messages:
                        view:
                          type: message
                          source: ../../messages
                          where: item.parentFolderId eq parent.id
                          defaults:
                            parentFolderId: ${parent.id}
                  messages:
                    collection: message
                    permissions: mail
                    hooks:
                      beforeCreate: "set(parentFolderId=lookup(concat('/users/', owner.id, '/mailFolders'), 'wellKnownName', 'drafts').id, when=item.parentFolderId eq null)"
                  sendMail:
                    action:
                      permissions: mail
                      access: send
                      status: 202
                      steps:
        __SENDMAIL__
        seed:
          - foreach: "array(object('id', 'u1', 'displayName', 'Megan Bowen', 'mail', 'megan@contoso.com'), object('id', 'u2', 'displayName', 'Adele Vance', 'mail', 'adele@contoso.com'))"
            as: u
            do:
              - "create(in='/users', value=merge(u, object('userPrincipalName', u.mail)))"
              - foreach: "array('inbox', 'drafts', 'sentitems')"
                as: f
                do: "create(in='/users/${u.id}/mailFolders', value=object('id', concat(u.id, '-', f), 'displayName', f, 'wellKnownName', f))"
        """;
}
