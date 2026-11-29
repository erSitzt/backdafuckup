---
audience: [everyone]
group: administration
order: 60
---
# API and API tokens

Everything the console does, it does through the server's API. Scripts and tools use the same API with an
[API token](glossary.md#api-token) instead of a password. This chapter is for everyone who writes such scripts, and for
administrators who set up monitoring.

Every signed-in user can create API tokens for themselves, under **API Tokens** in the menu. A token acts as its user,
with that user's role.

## The API reference

**Administration → API Reference** opens the description of every endpoint in a new tab, with its parameters and
answers. It needs a role of your own (Read-only or higher). The machine-readable description is at
`https://<server>:9555/openapi/v1.json`.

## Create an API token

1. Open **API Tokens** and select **New token**.
2. Enter a **Name**: what uses the token, for example `nightly report` or `monitoring`.
3. Choose the **Access**:
   - **Full API access (acts as you)**: the token may do everything you may do in the console.
   - **Metrics only (Prometheus reads /metrics)**: the token reads the metrics and nothing else.
4. Choose when it **Expires**: after 30 days, after 90 days, after a year, or never.
5. Select **Create**.
6. Select **Copy** and keep the token in a safe place.

> [!IMPORTANT]
> The token (`bdfu_…`) is shown only once. The server keeps only a hash of it and cannot show it again. If you lose it,
> delete it and create a new one.

Create one token for each script or tool. Then you can delete one without touching the others.

- **Tokens are created in the console only**, signed in. A token cannot create tokens.
- **Active Directory users** get tokens only when an administrator has set a lookup account for the directory sign-in
  (see [Sign-in through Active Directory](users-and-roles.md#sign-in-through-active-directory)).

## Use a token

Send the token in the `Authorization` header of each request:

```bash
curl -H "Authorization: Bearer bdfu_…" https://backup01.example.com:9555/api/jobs
```

To start a job (with the job's id from the list of jobs):

```bash
curl -X POST -H "Authorization: Bearer bdfu_…" -H "Content-Type: application/json" -d '{}' \
  https://backup01.example.com:9555/api/jobs/<job id>/run
```

The panel **Using a token** below the list of your tokens shows these examples with your server's address.

- **The request acts as the token's user**, with that user's role at that moment. A Read-only user's token reads, but
  cannot run a job. A token of a user with a role on an [object group](glossary.md#object-group) may do what that
  role allows on the group's objects.
- **Requests with a token need no other header.** Requests from a browser with the console's sign-in need the header
  `X-BDFU-Request: 1` when they change something; a token never does.
- **The server's certificate:** with the server's own self-signed certificate, give your tool that certificate or its
  key to trust, rather than switching the check off.

## Metrics tokens for Prometheus

A token with **Metrics only (Prometheus reads /metrics)** reads `https://<server>:9555/metrics` and gets "forbidden"
everywhere else. Put it into the scrape configuration of Prometheus. The metrics name VMs, jobs, pools, storages and
repositories. How to set up the scrape is in [Monitoring with Prometheus](monitoring.md).

## See and delete tokens

The list under **API Tokens** shows your own tokens: the **Name**, the start of the **Token**, when it was **Created**,
when it **Expires**, and when and from which address it was **Last used**. A token for metrics is marked
**metrics only**.

To delete a token, select its delete button and confirm. Scripts that use it get "unauthorized" at once.

A token also stops working when:

- it expires;
- its user is locked or deleted;
- its user signs in through Active Directory or an identity provider and has not signed in to the console for 30 days.
  It works again after the next sign-in.

## Answers to look out for

| Answer | Meaning | What to do |
|---|---|---|
| 401 Unauthorized | The token is unknown, deleted or expired, or its user is locked out or has not signed in for too long. | Check the token under **API Tokens**; create a new one if needed. |
| 403 Forbidden | The token's user may not do this. The answer names the role it needs, for example "Your role Read-only does not allow POST /api/jobs/{id:guid}/run; it needs Operator." A metrics-only token gets this everywhere but `/metrics`. | Use a token of a user with that role, or ask an administrator for the role. |
| 429 Too Many Requests | Too many sign-in attempts from your address. | Wait a minute. |
