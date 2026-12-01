# Lurkout bridge for Claude

A small add-on for the Claude desktop app. It tells the Lurkout side panel what each Claude
session is doing (working, the step it is on, waiting for your approval, finished) and how
much of your 5-hour and weekly usage limits is used.

It only talks to `http://127.0.0.1:47613`, which is Lurkout on this same PC. Nothing is sent
to the internet, and only short labels go out (a file name, a command's first word), never
file contents or prompts. If Lurkout is closed, reports are dropped and Claude works as usual.

The usage limits are the figures Claude itself reports after each answer; the add-on does not
ask any server for them.

Lurkout's Setup card installs it: press **Connect** on the Claude line. To install it by hand,
from a terminal, with `<lurkout>` being the folder Lurkout.exe is in:

```
claude plugin marketplace add "<lurkout>\integrations"
claude plugin install lurkout-bridge@lurkout --scope user
```

Claude sessions started after that report to Lurkout.
