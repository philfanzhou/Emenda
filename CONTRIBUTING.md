# Emenda 贡献指南

请聚焦本次任务，除非明确要求破坏性变更，否则保持公开契约兼容。项目文档、Issue 和 PR 的标题与正文、评论、评审、讨论和提交说明均用中文。保留代码标识符、命令、协议字段、日志和引用原文。

Emenda 是供学习平台自托管的错题管理服务。产品行为见 [README](README.md) 和[项目文档](docs/README.md)。

## 环境要求

- .NET 10 SDK
- PostgreSQL 15（数据库测试）
- Docker（镜像构建与独立验收）

<a id="build-and-test"></a>

## 构建与测试

```bash
dotnet build src/Emenda.sln -c Release
```

测试计划由已构建程序集的真实发现生成，CI 与本地使用同一入口：

```bash
python3 script/verification/test_plan.py plan \
  --repo-root . --configuration Release \
  --output /tmp/emenda-test-plan.json

python3 script/verification/test_plan.py run-suite \
  --plan /tmp/emenda-test-plan.json --suite domain \
  --results-dir /tmp/emenda-test-results --repo-root .

python3 script/verification/test_plan.py run-suite \
  --plan /tmp/emenda-test-plan.json --suite service-fresh-process \
  --results-dir /tmp/emenda-test-results --repo-root .

python3 script/verification/test_plan.py run-suite \
  --plan /tmp/emenda-test-plan.json --suite service-portable \
  --results-dir /tmp/emenda-test-results --repo-root .
```

`run-suite` 只运行生成的过滤器并用 `dotnet vstest` 比较 TRX 与计划预期集合；不再依赖手工维护的 `FullyQualifiedName` 白名单。测试分类判据、分片和完整性校验见[测试验证说明](docs/development/TestVerification.md)。验证器自身的反例测试：

```bash
python3 -m unittest discover -s script/verification -p "test_test_plan.py" -v
```

PostgreSQL 套件（`postgres-1` … `postgres-4`、`postgres-backup`）需要任务专用的 PostgreSQL 15 管理连接，禁止连接业务库。运行前必须提供 `MISTAKE_MIGRATION_TEST_CONNECTION`、`MISTAKE_READONLY_TEST_CONNECTION`、`MISTAKE_LEGACY_GUARD_TEST_CONNECTION`、`MISTAKE_BACKUP_TEST_CONNECTION`，以及与 PostgreSQL 服务器主版本匹配的 `pg_dump`/`pg_restore` 容器 id（`MISTAKE_BACKUP_TEST_PG_CONTAINER`，由运行器通过 `docker exec` 使用）。缺少所需变量时 `run-suite` 会以非零状态明确阻塞。排除或跳过这些用例时，不能宣称数据库测试全部通过。Host 工厂通过进程环境变量传递配置，因此服务测试程序集串行执行。

真实 Host、PostgreSQL 和 S3 联合验收见[独立验证指南](docs/development/StandaloneVerification.md)。该入口已迁移到当前自动提取流程，不会编译或发布服务，执行验收前须先构建。本机没有 Docker/PostgreSQL 时该验收记为未执行。

## 文档影响与验证

- **判断影响。** 对照需求、实际改动和测试，从[项目文档](docs/README.md)追查接口调用方、数据迁移与引用旧行为的规格。行为、契约、数据结构、配置或验证方式变化时，在同一变更中更新对应权威文档和相关示例，其他位置仅引用。纯重构或补测试通常只需检查引用。
- **检查导航。** 按用户操作或调用步骤查找入口。仅当导航遗漏或误导时更新相关索引或已有功能地图。跨仓未同步时指出受影响的仓库和入口。
- **独立复核。** 按文档操作，用对应版本的测试或实际运行结果核实结论。涉及迁移时，核对迁移后的结构和接口查询结果，保留历史迁移记录。
- **修复与复验。** 文档过期就修正。实现偏离已批准的约定时保留约定，在任务范围内修复缺陷，超出范围则报告。修复后复查引用并重跑相关验证，交付时简述判断依据、结果和未验证范围。

## PR

- 行为变化须配套测试。
- 禁止提交密钥或特定部署环境的配置。
- 产品仍在从原平台拆分。除非任务明确调整产品边界，否则保留已有行为。
