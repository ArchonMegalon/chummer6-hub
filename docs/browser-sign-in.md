# Browser sign-in on chummer.run

Email uses a one-time link. A reader opens the link, enters the receiving address and confirms. The return destination stays with the ticket. An email already associated with a different account should be used through that account’s existing sign-in method. Start recovery email linking from Account.

## Enable email

1. Deploy the matching Identity and Hub builds together, with public email entry disabled during deployment. New Identity must enforce the expected recipient and reject normal sign-in tickets when the browser is already signed in.
2. On Identity set `IDENTITY_PUBLIC_BASE_URL=https://chummer.run`, `IDENTITY_EMAIL_PROVIDER_ORDER=emailit_api` and `IDENTITY_EMAILIT_FROM_EMAIL` to an approved sender on the verified domain. Supply `CHUMMER_IDENTITY_EMAILIT_API_KEY_SECRET` privately to Identity only. Keep preview delivery and link tracking off. Leave unrelated notification settings unchanged.
3. Enable `IDENTITY_EMAIL_START_ENABLED=true` on Identity and Hub. Keep the existing pause, recipient and request limits. Check a single requested sign-in, expiry, link previews, an existing signed-in browser, and the intended return destination. On an uncertain send, check delivery before requesting another link.

## Optional Discord and Facebook

Configure only providers with a registered app, a verified callback and a tested configuration. The public origin is exactly `https://chummer.run`. Store the standard Identity admin key and a persistent, separate `CHUMMER_SOCIAL_SUBJECT_KEY` (32 random bytes, base64 encoded) in the private Hub configuration. Changing that subject key or an app ID changes the identity mapping. Retain the key across rollbacks and OAuth secret rotations.

| Provider | Registered callback | Hub settings |
| --- | --- | --- |
| Discord | `https://chummer.run/auth/discord/callback` | `DISCORD_OAUTH_CLIENT_ID`, `DISCORD_OAUTH_CLIENT_SECRET`, `CHUMMER_DISCORD_OAUTH_ENABLED=true` |
| Facebook | `https://chummer.run/auth/facebook/callback` | `FACEBOOK_OAUTH_CLIENT_ID`, `FACEBOOK_OAUTH_CLIENT_SECRET`, `FACEBOOK_GRAPH_VERSION`, `CHUMMER_FACEBOOK_OAUTH_ENABLED=true` |

Confirm support for the selected Graph version before activation. The client allows v23.0 and v24.0. Enable each provider independently. These buttons start sign-in with a provider-specific identity. They request basic profile access only and never join accounts by display name or email. Keep using the original sign-in method to reach an existing account.
