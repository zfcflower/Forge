---
id: forge-approval
type: module-design
title: Forge.Approval
parent: forge-architecture
---

# Forge.Approval

用户插件的源码哈希审批引擎。纯逻辑 + SQLite 持久化(`Microsoft.Data.Sqlite`);AOT 兼容(无反射,Legacy 导入走源生成的 `ApprovalJsonContext`)。

## Rules

- **R1** 只有三个候选哈希与记录一致、且组合指纹等于 `ApprovedHash` 时才 `Allowed`;无记录是 `RequiresApproval`。
- **R2** `Disabled`/`Uninstalled` 是 `Blocked`:`SetApproved` 不能解封,`Revoke` 对它们是空操作,`Enable` 只解 `Disabled`。
- **R3** 每次写是一个事务:提交成功后才发布到内存快照;写失败或取消时库与内存都不变,不重试。
- **R4** 写方法返回时记录已落盘:掉电不会丢掉一条已确认的批准或撤销。
- **R5** 不可用的库(坏字节、路径是目录、schema 版本更高、无法识别的列值、非规范时间戳)在构造期抛 `InvalidDataException`,绝不返回空 store;`Reload` 与失效重读遇同一失败时抛同一异常且不换快照。
- **R6** legacy JSON 只在 `user_version` 0→2 的那次事务里导入;`approval_meta` 的导入标记是权威,已撤销的审批不会复活。
- **R7** 本模块没有删除记录的 API;永久封锁用 `Upsert(Uninstalled)` 并清空 `ApprovedHash`。

## 边界

- 持久化记录是权威;`Evaluate` 是无 IO 的纯函数,读路径来自 store 的内存快照,重启恢复 = 新建 store 或 `Reload()`。
- 不负责 UI 审批交互、权限执行(属主程序)或插件发现(属 ExtensionHost)。
- `PluginRecord`、`ApprovalEngine`、`Hashing`、`ApprovalJsonContext` 的语义与存储机制无关:映射只发生在 `ApprovalStore` 内部的 SQL 行上。

## 关键决策

**组合指纹。** `ApprovedHash` = `SHA256(SourceHash + DependencyHash + SdkVersion)`,三者任一漂移即批准失效;行尾归一化(CRLF/CR/LF 等价)使纯行尾修改不失效。生产 `DependencyHash` 由 ExtensionHost 的 `DependencyHashSchema` v2(域分离 + 长度定帧)算出;`Hashing.DependencyHash` 的 name@version 格式不用于生产(见 forge-extension-host)。

**状态矩阵。** `Draft` → `RequiresApproval`(可批准提升);`Disabled`/`Uninstalled` → `Blocked`。`SetApproved` 只刷新内容哈希并保留 `Disabled`/`Uninstalled`;`Enable` 解 `Disabled` 后,有 `ApprovedHash` 回 `Approved`,否则回 `Draft`。

**数据库布局。** `<directory>/approvals.db`,一行一个 `<pluginId, version>`,主键是 TEXT 复合键、默认 BINARY collation:与 `StringComparer.Ordinal` 一样只对逐字节相同的 UTF-8 相等。`status` 与 `origin`(`Installed`/`Bundled`/`BuiltIn`,`NOT NULL DEFAULT 'Installed'`)存枚举名;时间戳存 ISO-8601 `"O"` 文本,另存 `updated_utc_ticks`。`List()`/`Get(pluginId)` 的排序在 C# 快照里做,不在 SQL 里 `ORDER BY`——不同 offset 的 ISO 文本字典序不等于时间序。`approval_meta` 存一次性迁移标记;`PRAGMA user_version` 是 schema 阶梯:0 = 新建或 0 字节空库,1 = 无 origin 列,2 = 当前,>2 = 更新版本的程序写过。

**Agent 编写扩展的删除与回滚。** `plugin.delete`(forge-extension-host)以 `Upsert(Uninstalled)` 并清空 `ApprovedHash` 实现永久封锁:同 id+version 此后一直 `Blocked`,Agent 必须换版本号。跨版本 `extensions.commit` 成功后对旧版本 `Revoke`(→ `Draft`);回滚按字段原样 `Upsert` 回旧记录。这些都只用既有状态机。

**只读旁路。** `CountReadOnlyAsync`(`plugin_approval` 的行数)与 `ListReadOnlyAsync`(全部记录,按插件 id + 版本排序)用一条只读、非池化连接,给 App 的设置页与状态面用:文件不存在或没有表返回空,其余 SQLite 失败上抛,由调用方显示“不可读”。

**写冲突与重试。** 写冲突按固定等待预算排队,耗尽后 `SqliteException` 原样上抛,不重试、不包装:审批与撤销是安全相关操作,一次静默丢更新比一次可见的失败危险得多。之所以在事务开始就取写锁,是因为读后升级为写在有别的写者提交后会得到 `SQLITE_BUSY_SNAPSHOT`,busy handler 不介入——那就是一次静默丢更新。`CancellationToken` 只在事务开始前检查(不提供“提交中取消”),取消时库与内存都不变。

**连接与文件。** 同一 store 实例上的调用串行执行,不丢更新;`Dispose` 后 `approvals.db`/`-wal`/`-shm` 不再被占用,可删除或移动,调用方必须 `Dispose`。

**WAL 回退。** `PRAGMA journal_mode = WAL` 的返回值才是实际模式:返回其他值(共享内存不可用的网络/重定向目录)时按回滚日志模式继续,并在 stderr 写一行 `forge-approval: '<db>' cannot run in WAL mode (...)`,`JournalMode` 属性给出实际值。两种模式都正确,验收不得以 `-wal`/`-shm` 文件存在为条件。

**读路径与跨进程可见性。** `Count`/`Get`/`List` 从内存快照作答,先读 `PRAGMA data_version`,变了才整表重读并换快照。三条快照路径(构造、`Reload()`、失效重读)都先读版本、后读行:反过来时,两次读之间落地的外部 `Revoke` 会让版本追上陈旧行,该快照从此被当作当前。快照与版本只在整表读成功后一起替换。

**一次性 legacy 导入。** 旧版本写 `<directory>/approvals.json`。打开时若 `user_version = 0`,在同一个 IMMEDIATE 事务里建表、导入、写 `approval_meta.legacy_import=<utc>` 并把 `user_version` 置 2。导入条件:无标记、`plugin_approval` 为空、JSON 存在;空 `pluginId`/`version` 的行跳过,同键后者胜。提交后尽力把文件改名为 `approvals.json.migrated`(改名失败不影响正确性)。不用“表空就导入”:那会让被写回的旧 JSON 整批复活已撤销的审批。`ApprovalStoreOptions.ImportLegacyJson = false` 时跳过读取但同样写标记。导入失败时事务回滚:库仍 `user_version = 0`、JSON 原样保留,下次打开重试。

**失败即封闭。** 构造期失败统一包成 `InvalidDataException`(消息含路径):`SQLite 26 NOTADB`、路径是目录(`14/526 CANTOPEN`)、schema 版本过高、`status`/`origin` 不在枚举名内、legacy JSON 不是合法审批列表。时间戳列只接受与 `ToString("O")` 逐字符相等的文本(带 offset、7 位小数);无 offset、`Z`、`-00:00`、精度不足、空值、非文本都抛 `InvalidDataException`,消息指名库路径、行(`pluginId version`)与列名。写路径在事务内读到坏行时同样上抛并回滚。`ExtensionHost` 的 `Program` 把 `InvalidDataException`/`IOException`/`UnauthorizedAccessException` 映射为“state … is unusable”并 exit 1。运行期失败(只读库、磁盘满、busy 超时)以 `SqliteException`(8/13/5)上抛,内存不变。

**单属主是约定,不是存储要求。** 两个 `ApprovalStore` 共用同一个数据目录时,逐行事务保证存储层不丢更新,`data_version` 让对方的提交可见;约定仍是一个数据目录只有一个 ExtensionHost 写审批记录,因为多实例会在“谁的 approve 先到”上竞争。
