# AI developers: start here

This repository has permanent project context.

1. **Read [CLAUDE_CONTEXT.md](CLAUDE_CONTEXT.md) first**, completely. Section 18 says where things stand.
2. **Check the real state:** `git status`, the current branch and `git log`. The document can be out of date; the repository wins.
3. **Check protected files** (section 14). Never modify `SAPB1WebPortal/frontend/sap-b1-web/src/native/platform.ts`.
4. **Continue from the latest verified state.** Do not rebuild what already exists. Some live features may not be committed yet (section 13): if their files are missing, ask the owner before writing anything.
5. **Update CLAUDE_CONTEXT.md** after significant changes (section 20).
6. **Never destroy user changes:** no `git reset --hard`, `git clean`, stash, force-push or bulk deletion.

No commit, push, deployment or production SAP access without the owner's explicit instruction. Never put secrets, server details or business data in tracked files.
