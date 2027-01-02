# Emenda 贡献指南

请聚焦本次任务，除非明确要求破坏性变更，否则保持公开契约兼容。项目文档、Issue 和 PR 的标题与正文、评论、评审、讨论和提交说明均用中文。保留代码标识符、命令、协议字段、日志和引用原文。

Emenda 是供学习平台自托管的错题管理服务。产品行为见 [README](README.md) 和[项目文档](docs/README.md)。

## 环境要求

- .NET 10 SDK
- PostgreSQL 15（数据库测试）
- Docker（镜像构建）

<a id="build-and-test"></a>

## 构建与测试

```bash
dotnet build src/Emenda.sln -c Release
dotnet test src/Tests/Emenda.Domain.Tests/Emenda.Domain.Tests.csproj -c Release
dotnet test src/Tests/Emenda.Service.Tests/Emenda.Service.Tests.csproj -c Release --filter "FullyQualifiedName!~PostgresTests"
```

提取与数据库结构测试（含 `RetiredSourceSchemaPostgresTests`）要求 `MISTAKE_MIGRATION_TEST_CONNECTION` 指向任务专用的 PostgreSQL 管理连接，禁止连接业务库。其他 PostgreSQL 测试由各自的 `MISTAKE_*_TEST_CONNECTION` 控制。排除或跳过这些用例时，不能宣称数据库测试全部通过。Host 工厂通过进程环境变量传递配置，因此服务测试程序集串行执行。

真实 Host、PostgreSQL 和 S3 联合验收见[独立验证指南](docs/development/StandaloneVerification.md)。该流程仍引用已移除的 `/api/intake/uploads`，需先适配提取流程。验收脚本不会编译或发布服务，执行验收前须先构建。

## 文档影响与验证

- **判断影响。** 对照需求、实际改动和测试，从[项目文档](docs/README.md)追查接口调用方、数据迁移与引用旧行为的规格。行为、契约、数据结构、配置或验证方式变化时，在同一变更中更新对应权威文档和相关示例，其他位置仅引用。纯重构或补测试通常只需检查引用。
- **检查导航。** 按用户操作或调用步骤查找入口。仅当导航遗漏或误导时更新相关索引或已有功能地图。跨仓未同步时指出受影响的仓库和入口。
- **独立复核。** 按文档操作，用对应版本的测试或实际运行结果核实结论。涉及迁移时，核对迁移后的结构和接口查询结果，保留历史迁移记录。
- **修复与复验。** 文档过期就修正。实现偏离已批准的约定时保留约定，在任务范围内修复缺陷，超出范围则报告。修复后复查引用并重跑相关验证，交付时简述判断依据、结果和未验证范围。

## PR

- 行为变化须配套测试。
- 禁止提交密钥或特定部署环境的配置。
- 产品仍在从原平台拆分。除非任务明确调整产品边界，否则保留已有行为。
