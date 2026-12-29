# Boundwright Telegram Bot Privacy Notice

Last updated: 2026-12-29

This notice describes the Boundwright Telegram bot when it is used as a task-intake channel.
Boundwright is an open-source project; its source code and operational configuration determine
the deployment that receives and stores the data described here.

## What the bot does

The bot accepts the supported task-intake command:

```text
/implement <project-alias> <reference>
```

The bot forwards an accepted command to the Boundwright Control Plane. The message text is treated
as untrusted task instructions. It does not grant permission to a project, choose a repository, or
choose a branch.

## Data processed

For an update, the adapter may process:

- the Telegram bot id and update id;
- the numeric Telegram sender id and chat id; and
- the text of a supported message, which becomes the task reference.

The Control Plane uses a configured sender allowlist and project ownership checks to resolve the
numeric sender id to a Boundwright actor. Repository URLs and branches come from a configured
`(chat, project)` binding, never from the Telegram message.

Unsupported messages are ignored. Forwarded messages are not used as task authority and their text
is not read by the intake path. Refusals and accepted task-intake records may be stored in the
Control Plane's PostgreSQL database and audit history. The deployment operator controls that
database, its access, and its retention settings.

The bot does not use this data for advertising, profiling, or sale. It does not request contact
lists, phone numbers, location, or payment information.

## Credentials and transport

The bot uses Telegram long polling over HTTPS; it does not require a public webhook, certificate,
or ingress. The BotFather token is stored by the deployment operator as a mounted secret and is
used only to call the Telegram Bot API. It is not included in task records, replies, logs, or audit
events.

The adapter sends accepted update data to the configured Boundwright Control Plane. Access to the
Control Plane is restricted by its authentication, sender allowlist, project ownership, and audit
rules.

## Your choices

Do not send secrets, passwords, access tokens, or sensitive personal information to the bot. To
stop using the bot, remove it from the group or ask the deployment operator to remove your numeric
Telegram id from the sender allowlist. Telegram's own privacy policy and account controls also
apply to messages sent through Telegram.

## Contact

For questions about a particular Boundwright deployment, contact its operator. For the project
itself, use the [Boundwright repository](https://github.com/boundwright/Boundwright).
