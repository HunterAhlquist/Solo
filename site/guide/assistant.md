---
title: Assistant
lede: Ask what to do next, what blocks a task, or what a design doc says. The Assistant is part of the Solo AI extension.
---

> The Assistant is part of an extension. Your instance has it only if an administrator installed the `solo-mcp` package and [set up a model](#set-up-the-assistant). See [Themes and extensions](../admin/packages.md).
{: .note}

## Ask a question

1. Select the face in the app bar. In the [app for iPhone](app.md), select the **Assistant** tab.
2. The first time, read what is sent and who receives it. Then select **Accept**. You cannot ask a question before you accept.
3. Type your question.
4. Press Enter. In the app for iPhone and iPad, select **Send**.

The Assistant looks up what it needs and then answers. A line with an icon shows each thing that it looked up. Task numbers in the answer are links.

The Assistant knows which page you are on. On a board, you can ask about "this board". On an iPhone, it knows the page that you came from.

- To add to your question while the Assistant works, type more and send it. The Assistant reads it at its next step.
- To stop the answer, clear the box and select **Stop**. Solo keeps the part that you have.
- To start again, select **New chat**.
- To open an earlier chat, select **History**.

## What the Assistant can do

- It reads the projects, boards, epics, tasks, comments and members that you can read.
- It reads the text of your design docs, if your instance has the [Design Docs](design-docs.md) extension. If the model can see pictures, the Assistant can also look at images, sketches and concept art in them.
- It cannot change anything. To let an AI program change your tasks, use [MCP access](mcp.md).

One chat holds up to 20 pictures. To look at more, start a new chat.

An answer can be wrong. Open the tasks that it names before you act on it.

## Who sees your chats

Only you can open your chats. A super admin can see how many questions each person asked, but not the questions. Solo deletes a chat 90 days after its last message.

Your question, and what the Assistant looks up to answer it, goes to the AI model that your administrator chose. This includes your name, the earlier messages of the chat, the pictures that it looks at, and the page that you have open. If that page is a task, its description and comments are included. The line below the chat gives the name of the model.

Solo does not send the email addresses, the pictures or the super admin status of people's accounts. An email address that someone wrote in a task or a design doc is sent with the rest of the text.

If the provider is Anthropic or OpenAI, each question also has an ID that stands for you. The provider can use it to trace misuse to one person instead of to everyone on your instance. The ID is a hash. It does not contain your name or email address. Your instance's own model server does not receive this ID.

If your administrator changes the provider or the address of the server, Solo asks you to accept again, unless you accepted that one before. You can read your earlier chats without accepting.

## Set up the Assistant

You must be a super admin.

1. Open **Admin settings**.
2. Below **Extensions**, select **Solo AI**.
3. Select a provider:
   - **Anthropic** or **OpenAI**. Enter an API key. The provider bills the account of the key.
   - **Your own server**. Enter the address and the context size of a server that has an OpenAI-compatible API, such as LM Studio or Ollama. The Solo server must be able to connect to it.
4. Select a model. The model must be able to use tools. To let the Assistant look at sketches and images, choose a model that can also see pictures.
5. Select **Test**. The result says if the model can see pictures.
6. Select **Save**.

The Assistant then appears in the app bar. Other people see it when they next load Solo.

> Claude Opus 5.6 answers only when the Anthropic organization lets Anthropic keep requests for 30 days.
{: .note}

Before you turn on the Assistant for your team, read the terms of your provider:

- Use an API key that belongs to your organization. The owner of the key is responsible for what people ask with it.
- Do not use the Assistant to judge the work of a person, unless you tell that person and a person examines the result.
- If people below 18 use your instance, make sure that the provider permits it.

You can also change these settings:

- **Tokens per person per day** limits what each person can use.
- **Excluded projects** are never sent to the model. The Assistant cannot open them for anyone. If you exclude a project later, existing chats no longer send what the Assistant read from it.

Solo encrypts the key and does not show it again. If you change the provider or the address, enter the key again. To keep the key out of the database, set it in the [configuration](../admin/configuration.md).
