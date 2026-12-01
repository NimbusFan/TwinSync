# 客户使用场景回归

本轮重点修复：手动同步缺少离线结果通知、拉取完成后对端仍待同步、删除记录未确认，以及接收端状态没有随核对结果更新。

测试使用独立数据目录、真实本地 TLS 服务和独立 Edge 浏览器。网络故障由受控 TLS 代理注入；未修改用户正在使用的数据。

## 验证范围

| 场景 | 验证点 | 自动化入口 |
| --- | --- | --- |
| 对方未启动，点击立即同步 | 显示具体设备未上线或无法连接，保留上次成功时间和本地文件 | CustomerScenarios；web-contract.test.cjs |
| 对方重新上线 | 重试后双方概览、待同步筛选和持久化索引一致 | CustomerScenarios |
| 对方新增、修改、删除文件，由本机拉取 | 回传版本确认，双方不再保留待同步标记 | CustomerScenarios |
| 本机推送文件 | 两端状态一致，记录实际数据量 | CustomerScenarios；ActivityCases |
| 文件新增后、首次传输前就被删除 | 确认双方不存在，清理删除记录的待同步状态 | CustomerScenarios |
| 两端同时新增不同文件并点击同步 | 双方新增文件均保留，后续核对可收敛，无重复传输 | CustomerScenarios，三轮 |
| 完成核对前出现新的远端文件 | 本次不误报成功，重试后一致 | CustomerScenarios |
| 确认响应失败 | 不误报完成，重试只核对而不重复传输已有内容 | CustomerScenarios |
| 旧确认到达时文件已修改 | 旧确认不覆盖新版本或消除其待同步状态 | CustomerScenarios |
| 动态通知失败 | 实际同步状态仍由版本确认更新，不依赖通知成功 | CustomerScenarios |
| 同步方向阻止某项变更 | 不误报双方一致，保留文件，恢复双向后可收敛 | CustomerScenarios |
| 接收端服务退出后重新启动 | 从磁盘恢复身份和索引，再次同步双方状态一致 | CustomerScenarios |
| 两端同时修改同一文件 | 冲突与版本保护 | ConflictCases |
| 同步期间删除目录 | 发送、接收及拉取方向停止旧任务，不复活目录，后续新文件可同步 | DirectoryRaceCases |
| 扫描、网络等待期间暂停 | 及时取消，恢复后可继续 | PauseScanCase；PauseNetworkCase；浏览器回归 |
| 中断、临时网络错误、损坏续传前缀 | 检查点恢复、延迟重试及完整内容校验 | ResumeCases |
| 撤销共享、暂停设备、移除设备 | 旧任务失效，不能继续写入 | AuthorizationCases |
| 文件被占用、根目录不可用 | 避免虚假删除与数据覆盖，解除占用后恢复 | ScanRaceCases；SourceSnapshotCases |
| 目录迁移及升级 | 保留原文件，验证迁移与暂停状态 | Verify；安装包回归 |
| 空文件、中文、深层路径和临时缓存 | 内容校验、路径边界及缓存隔离 | 原生、安全、续传及隐藏缓存回归 |
| 动态重启保留、设备信息、统计和诊断脱敏 | 信息完整且不导出个人文件细节 | ActivityCases；JournalCases |
| 共享邀请更新时读取列表 | 配置锁保护枚举，连续更新与读取不产生集合修改异常 | CustomerScenarios |
| 页面持续刷新、慢目录请求、暂停和离线提示 | 实际浏览器操作与后端结果一致，无脚本异常 | web-contract.test.cjs |

本轮最终同步回归通过 1081 项检查，其中客户操作链新增验证 118 项；浏览器已实际点击同步并验证离线设备错误通知。安全、托盘、索引和安装器另有独立回归。

## 运行

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/test.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/test-web.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/test-setup.ps1 -InstallerPackage dist/TwinSyncSetup.exe
~~~

这些回归覆盖上表中的操作与故障，不代表已经穷尽所有硬件、网络和系统组合。真实无线网络、系统休眠、断电和跨磁盘性能仍需在实际设备上验证；本轮未以本机模拟结果代替这些实机结论。
