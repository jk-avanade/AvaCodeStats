# Keep main up to date

Once a feature or bug fix works, run `dotnet test`, commit the change and integrate it into `main`. Verify that local `main` and `origin/main` contain the commit. Completed fixes must survive a clean checkout.

Before installing AvaCodeStats, inspect the main checkout for local changes that a separate worktree would miss. Preserve unrelated edits. Build from the tested, integrated commit and verify the installed version and the behaviour that changed. If a required review or other blocker prevents integration, state what is still outstanding.
