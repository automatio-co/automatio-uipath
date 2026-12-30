# Automatio Agent Activities

Give a task to an [Automatio](https://automatio.ai) agent from a UiPath workflow and go on with its answer. The agent searches the web and reads pages on its own. Four more activities read a task later, search the web, read one page or take a screenshot.

## What you need

- UiPath Studio 25.10 or newer, with a cross-platform or a Windows project, in Visual Basic or C#. The package is built for .NET 8, so projects made with 24.10 can use it too, but we did not test that version.
- An API key. Create one at [automatio.ai](https://automatio.ai/integrations?tab=api-keys). Tick **Agent runs** for tasks and **Data tools** for the other activities, and set a credit limit on the key.

Each call spends credits of the account the key belongs to.

## Set it up

1. Install the package **Automatio.Agent.Activities** in **Manage Packages**.
2. In Orchestrator, add an asset of the type **Credential**. Its name is up to you, for example `Automatio`. Put the API key into the password field.
3. In the workflow, use **Get Credential** to read the asset, and pass its password to **API Key** of the Automatio activity.

The key is a `SecureString`, so it does not appear in the workflow file or in the logs.

## Activities

### Run Agent Task

Gives the agent a goal in plain words and waits for the answer.

| Field | Direction | Type | What it is |
| --- | --- | --- | --- |
| Goal | In | String | What the agent should do. It sees only this text, so name the page, the format and what to leave out. |
| API Key | In | SecureString | The key. |
| Max Wait (Minutes) | In | Int32 | How long to wait. 10 when you leave it alone. |
| Continue Task ID | In | String | The ID of an earlier task. The agent then knows what was done in it. |
| Reference | In | String | The same reference with the same goal never starts a second task. Use the reference of a queue item, so that a retry does not pay twice. |
| Answer | Out | String | The agent's answer. |
| Status | Out | String | `completed`, `running` or `awaiting_input`. |
| Stopped Early | Out | String | Why a completed task ended before the agent was done, for example `credit_limit`. Empty when it ended by itself. |
| Credits Spent | Out | Double | The credits the task has spent so far. |
| Task ID | Out | String | For **Get Agent Task**. |

A task that takes longer than the wait goes on. **Status** is then `running`: read the answer later with **Get Agent Task**. With `awaiting_input` the agent has a question: answer it in Automatio, then read the task again.

When you stop the job while it waits, the task is cancelled too, so it stops spending.

### Get Agent Task

Reads the status and the answer of a task that was started earlier. **Max Wait (Minutes)** is 0 when you leave it alone, which looks once.

### Search the Web

Returns a DataTable with the columns **Title**, **Url**, **Description** and **Date**. Give a country as two letters, for example `de`, for local results.

### Read Web Page

Returns the main text of a public page as Markdown, and its title.

### Take Web Screenshot

Returns a link to a picture of a public page. The link works for a limited time, so name a file in **Save As** to keep the picture. Switch on **Full Page** for the whole page.

## When something goes wrong

An activity that cannot do its work throws an `AutomatioException` with the reason in words. Put it in a **Try Catch** when the workflow should go on.

| What it says | What to do |
| --- | --- |
| The API key is wrong or was deleted | Create a new key and put it into the credential asset. |
| No credits are left, or the key has reached its limit | Add credits, or raise the key's limit. |
| This key may not do that | Tick **Agent runs** or **Data tools** on the key. |
| The answer is shown in Automatio only | The task may have used your Google data. Open the link in the message. |

A start of a task and a look at it are repeated after a network error, and a repeated start never makes a second task. A search, a page or a screenshot is not repeated after a server error, because the first call may have been paid.

## Data

The goal, the query or the address you pass is sent to `https://automatio.ai` over HTTPS together with the key. Nothing else from the workflow or the robot is sent. See the [privacy policy](https://automatio.ai/privacy).

## Build it yourself

```bash
dotnet test test/Automatio.Agent.Tests
dotnet pack src/Automatio.Agent.Activities -c Release -o out
```

Automatio makes this package. It is not a UiPath product. UiPath and Studio are trademarks of UiPath.

Help: support@automatio.ai. License: MIT.
