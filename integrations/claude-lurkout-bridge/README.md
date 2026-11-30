# Lurkout bridge for Claude

A small add-on for the Claude desktop app. It tells the Lurkout side panel what each Claude
session is doing (working, the step it is on, waiting for your approval, finished) and how
much of your 5-hour and weekly usage limits is used.

It only talks to `http://127.0.0.1:47613`, which is Lurkout on this same PC. Nothing is sent
to the internet, and only short labels go out (a file name, a command's first word), never
file contents or prompts. If Lurkout is closed, reports are dropped and Claude works as usual.

The usage limits are the figures Claude itself reports after each answer; the add-on does not
ask any server for them.

This folder is the saved copy. While it is being developed, the live copy is loaded from
Claude's `dev-mods` folder for the session that built it.
