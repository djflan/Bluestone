# GitHub review mechanics

Read state before drafting or reconciling comments. Prefer `gh` for GitHub operations.

```sh
gh pr view <number> --json url,baseRefOid,headRefOid,reviewDecision,reviewRequests
gh api --paginate repos/<owner>/<repo>/pulls/<number>/reviews
gh api --paginate repos/<owner>/<repo>/pulls/<number>/comments
gh api --paginate repos/<owner>/<repo>/issues/<number>/comments
```

- The REST inline comments alone do not provide full thread state. Read GraphQL `reviewThreads` with pagination,
  including `isResolved`, `isOutdated`, and replies, before classifying a thread. Paginate nested comments if needed.
- Review summaries, inline findings, and general discussion can have different authors. Do not filter by a single
  bot login. A review overview may repeat an unresolved thread without having rechecked it. Verify at head.
- Work from one pinned head. If it advances, check what changed before treating prior evidence as current. Group
  duplicate comments by root cause; when asked to address findings, fix related cases in a batch rather than
  pushing once per comment.
- Post only when authorized. Refresh head and threads first, then post one review with actionable inline comments
  at valid changed lines. Label evidence as reproduced or inferred. During an authorized fix cycle, reply to each
  thread with the fix commit or reason for not changing it, verify the reply, then resolve the thread.
- GitHub's automatic Copilot review is not the independent Claude/GPT pair. Do not label its output a dual review.
