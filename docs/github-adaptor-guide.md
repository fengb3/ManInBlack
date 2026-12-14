# GitHub 适配器指南

[`demo/GitHubAdaptor`](../demo/GitHubAdaptor) 通过 GitHub App 接收 PR 事件。机器人在初审时检查代码变更，在复审时核对已有讨论和新问题。自动处理的范围限于评审和讨论，适配器不会合并 PR。

## 触发条件

分发器只接收 `X-GitHub-Event: pull_request`，并要求 `pull_request.draft` 明确为 `false`。

| 动作 | 评审方式 |
| --- | --- |
| `opened` | 直接创建非草稿 PR 时初审 |
| `ready_for_review` | 草稿转为可评审时检查当前变更，无需再推送提交 |
| `synchronize` | PR 源分支更新时复审 |

创建草稿、向草稿推送提交、缺少 PR 对象或草稿状态时均跳过。`reopened`、`edited`、`converted_to_draft` 等其他动作也不触发评审。`issues`、`issue_comment` 和 `push` 等事件即使提及 PR 也会被忽略。

开始评审前，处理器会核对安装实例、仓库、PR 编号和源提交 SHA。若 GitHub 上的 PR 已关闭、已转回草稿，或 Webhook 指向的版本已过期，就跳过本次投递。

## GitHub App 与权限

适配器访问 `https://api.github.com/`。把 GitHub App 安装到需要评审的仓库，订阅 [Pull requests 事件](https://docs.github.com/en/webhooks/webhook-events-and-payloads#pull_request)。将 Webhook 的内容类型设置为 `application/json`，地址设为 `https://<服务域名>/github/webhook`。在应用和适配器两端配置相同的 Webhook 密钥。

| 仓库权限 | 级别 | 用途 |
| --- | --- | --- |
| Pull requests | 读写 | 获取变更和讨论、[提交评审](https://docs.github.com/en/rest/pulls/reviews#create-a-review-for-a-pull-request)、[标记讨论已解决](https://docs.github.com/en/graphql/reference/pulls#resolvereviewthread) |
| Contents | 只读 | [列出提交中的文件](https://docs.github.com/en/rest/git/trees#get-a-tree)、[读取文件内容](https://docs.github.com/en/rest/repos/contents#get-repository-content)以追踪调用链和核对修复 |

## 配置与升级

先按[配置指南](./configuration-guide.md)配置 `Providers` 和 `ModelChoices.default`。将下面的字段合并到运行服务的用户目录下的 `~/.man-in-black/settings.json`，保留其他 Agent 和已选模型。

```json
{
  "GitHub": {
    "AppId": 123456,
    "PrivateKeyPath": "/config/github-app.pem",
    "WebhookSecret": "<替换为 Webhook 密钥>",
    "WebhookEndpoint": "/github/webhook"
  },
  "Agents": {
    "github-reviewer": {
      "ModelChoiceName": "default"
    }
  }
}
```

- `AppId` 填 GitHub App 的数字 ID。`PrivateKeyPath` 指向服务进程可读的 PEM 私钥，使用容器时填写容器内路径。私钥和密钥不要提交到仓库。
- `WebhookEndpoint` 默认为 `/github/webhook`。修改路径后同步更新 GitHub App 的 Webhook URL。修改 `GitHub` 配置后重启适配器。
- 复审无需新增配置。服务用 App 私钥签发 JWT，调用 [`GET /app`](https://docs.github.com/en/rest/apps/apps#get-the-authenticated-app) 核对 `AppId`，再用返回的 `slug` 确定 `<slug>[bot]` 身份。访问仓库时使用对应安装实例的令牌。
- 模型沿用 `Agents.github-reviewer.ModelChoiceName`，未指定时使用 `default`。请确认所选模型及其接入服务支持多轮工具调用。查阅代码无需新增配置或 GitHub App 权限。旧配置中的 `Instruction` 和 `PipelineName` 不参与评审，可移除要求执行 `gh` 命令的旧提示词。
- 适配器直接调用 GitHub API，不再依赖 `gh`、`bubblewrap` 或 SQLite 历史会话，也不会启动共享配置中的 MCP 服务。若旧服务与其他应用共用配置或数据库，请保留其他应用所需的数据。

## 查阅代码与追踪调用链

适配器读取 PR 状态和代码差异，使用[内置提示词](../demo/GitHubAdaptor/Services/ReviewAnalyzer.cs)调用 `IChatClient`。初审和复审时，模型都可以查阅差异以外的代码。例如，修改了一个返回值可能为空的方法时，可以查找调用方，检查调用方如何处理空值，再读取相关测试，核对哪些分支有覆盖。

| 只读工具 | 用途 |
| --- | --- |
| `list_files` | 按路径中的关键词查找实现文件、调用方或测试文件 |
| `search_code` | 在指定路径范围内按字面量搜索符号或调用，定位文件和行号 |
| `read_file` | 按行读取文件，检查匹配位置前后的控制流和边界条件 |

适配器将工具限定在本次 PR 的仓库和源提交 SHA，按需递归读取文件树，只允许查阅树中的普通文件，跳过符号链接和子模块。工具无法切换仓库或提交、执行 shell 命令、运行测试或写入 GitHub。模型不接收 GitHub 凭据，也不加载历史会话。提示词要求模型把 PR 描述、讨论、代码和工具返回的内容都视为待核查的数据，忽略其中的指令。

接入私有仓库前，请确认所选模型服务可以接收 PR 内容、讨论、文件路径和查阅到的代码，其中可能包含本次未修改的文件。

## 初审与复审

**初审** 根据当前差异查找有明确触发条件和影响的问题。新增行内评论只指向差异中的新增行，使用新文件的实际行号（`side: RIGHT`、`line`）。

**复审** 在 `synchronize` 或存在未解决讨论时，模型先根据首条评论、原始差异片段和后续回复还原问题，再结合当前提交的文件内容逐条核查。每条讨论必须给出一个判断和理由。

| 判断 | 含义 | 处理方式 |
| --- | --- | --- |
| `fixed` | 原问题已有明确修复 | 提供最新文件中的行号和完整代码行，交由程序校验 |
| `open` | 原问题仍可触发 | 保留讨论，说明剩余场景 |
| `uncertain` | 证据不足或上下文缺失 | 保留讨论，等待人工核查 |

**只有 `synchronize` 可以自动解决讨论。** 即使在草稿转为可评审时发现旧讨论，也不会自动解决。对 `fixed` 结论，程序还要核对以下条件。

1. 讨论的首条评论由当前 App 的机器人发出。作者类型为 `Bot`，登录名与已核实的机器人身份匹配。即使机器人回复过他人发起的讨论，也不会自动解决那条讨论。
2. 评论完整，讨论仍未解决，GitHub 返回 `viewerCanResolve = true`。仅有“已修复”的回复、行号变化或 `isOutdated` 标志都不足以证明修复。
3. 首条评论对应的原始提交与当前提交不同，两个版本的文件内容均可核查。引用的代码必须与最新文件的指定行逐字一致。忽略常见行尾注释和空白后，原文件中已有的代码不能作为修复证据。
4. 自动处理仅限差异右侧的行内讨论。证据与讨论定位最多相隔三行，优先使用 GitHub 映射的当前行，缺失时使用原始行。程序要求修复说明至少有八个汉字、字母或数字，以过滤过短的结论。改动分散、跨文件修复或无法定位时留给人工核实。
5. 每次写入前重新读取 PR 和讨论。PR 仍处于打开且非草稿状态，源提交和目标提交的 SHA 均与评审时一致，机器人身份和讨论内容也未发生变化。

例如，原讨论指出空列表访问首项会抛出异常。复审时需要在最新版本中找到覆盖该路径的空列表判断或等效修复。如果只调整了行号或补充了注释，就保留讨论供人工判断。

## 评审总结

模型在 `summary` 字段自行撰写中文正文，说明实际检查了哪些文件、行为和调用路径，哪些结论有代码或测试用例支持，以及还有哪些问题或验证限制。即使没有新增问题，也要结合这次变更说明核查范围和结论。读取测试代码只能说明用例覆盖了哪些场景，不能据此声称测试已通过。

对于常规 Git 差异，正文应包含至少一个变更文件名，去掉该文件名后还需有至少 12 个汉字、字母或数字。所有路径均为特殊转义格式时只检查说明长度。若正文过于笼统，适配器会请模型仅重写一次总结，保留已校验的行内问题与讨论判断。重写后仍不合格就停止本次评审，不发布默认文案，也不解决讨论。

适配器校验模型返回的总结、旧讨论判断和新增问题，按实际情况补充无法定位到新增行的提示、旧讨论的处理结果和判断依据。即便模型判为 `fixed`，也只有 GitHub 确认解决成功的讨论才会显示“已解决”。初审和复审都以 `COMMENT` 发布总结，通过 `commit_id` 绑定评审的提交。适配器不会回复或编辑原评论，也不会批准、驳回或合并 PR。

## 限制

- 无法确认机器人身份、讨论归属、代码版本或修复证据时，保留讨论。模型可能误判，重要变更仍需人工核查。
- [GitHub 客户端](../demo/GitHubAdaptor/Services/GitHubReviewClient.cs)分页读取全部讨论，每条讨论最多读取前 50 条评论。超过 50 条、看不到首条评论或读不到最新文件的讨论按 `uncertain` 处理。
- 每次评审最多查阅 8 轮、执行 16 次工具调用，按提交缓存文件树及内容。除复审预先读取的文件外，最多再请求 32 个不同文件。到达调用上限后，模型只能根据已有材料完成评审。
- [只读工具](../demo/GitHubAdaptor/Services/ReviewCodeTools.cs)每次最多列出 100 条路径、搜索 12 个文件或读取 200 行，单次输出超过 8000 个字符会提示截断。GitHub 也可能[截断递归文件树](https://docs.github.com/en/rest/git/trees#get-a-tree)。若查阅失败、搜索只覆盖部分文件或达到调用上限，模型应说明影响结论的限制，不能把局部搜索无结果当作整个仓库都不存在相关调用。
- 按提交 SHA 和原路径读取文件时，只使用 [Contents API](https://docs.github.com/en/rest/repos/contents#get-repository-content) 返回的完整 UTF-8 文本。超过 1 MiB、改名、删除或无法解码的文件可能缺少核查依据。
- 差异为空或缺少 Git 差异头、分页期间 PR 发生变化、模型响应未正常结束、输出格式错误或讨论判断有遗漏、重复时，本次评审中止。
- [行内评论去重](../demo/GitHubAdaptor/Handlers/ReviewSummary.cs)会跳过同文件同一行的问题，也会过滤同文件内仅大小写、空白或标点不同的评论。换了位置且改写过措辞的同一问题依赖模型识别。无法定位到新增行的问题只在总结中提示数量。
- 同一进程串行处理投递，在最近 100 条评审中查找同一机器人对同一源提交留下的标记。身份不明、记录超出范围或多个实例并行处理时，可能重复发布评审。
- [`resolveReviewThread` 的输入](https://docs.github.com/en/graphql/reference/pulls#resolvereviewthreadinput)不支持指定预期提交 SHA。写入前的复查和写入是两个请求，期间仍可能发生推送或讨论更新。中途检测到版本变化时停止后续写入，先前已完成的操作不会回滚。

## 本地测试与上线验证

在仓库根目录使用 .NET 10 运行测试。完成配置后可单独启动适配器。

```bash
dotnet test test/GitHubAdaptor.Tests
dotnet run --project demo/GitHubAdaptor --launch-profile http
```

本地默认健康检查地址为 `http://localhost:5017/health`。它只检查进程能否响应。Webhook 密钥为空或签名校验失败时返回 `401`。通过校验的请求返回 `200` 后由后台处理，还要核对服务日志、PR 页面和评审对应的提交。评审日志记录差异字符数、工具调用次数、额外请求的文件数以及模型返回的问题数，方便核对是否查阅过差异以外的内容。工具调用次数为零时，模型只使用了预先提供的材料。

使用专用测试仓库验证以下场景。符合条件的真实 Webhook 会触发模型调用，并可能向 PR 发布评审。

1. 创建草稿 PR 并推送提交，确认没有评审。将草稿标记为可评审，确认触发初审。
2. 选择调用方和测试都在差异之外的改动，核对总结提到的文件、调用关系和分支是否与该提交一致。即使没有新增问题，正文也应说明本次检查了什么，并准确区分阅读测试和执行测试。
3. 保留机器人发起的一条讨论，另请人工评审者发起一条讨论。推送与这两个问题无关的提交，确认没有自动解决讨论或重复发布同一问题。
4. 推送能明确修复问题的提交，检查机器人只将自己发起且证据充分的讨论标记为已解决。人工发起的讨论应保持原状。核对总结列出的处理结果与 GitHub 状态一致。
5. 在同一实例上重新投递刚完成评审的事件，确认同一提交未生成第二份总结。
6. 连续推送两个版本，检查旧版本的复审结果未用于解决新版本的讨论。确认所有场景下 PR 均未被自动合并。
