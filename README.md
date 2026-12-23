# GitHub Proxy Client (WinForms)

本地 GitHub 代理客户端，把本机访问 GitHub 的流量重写到所选镜像站。

## 构建

```
.\build.ps1
```

生成 `gh-proxy-client.exe`。

## 使用

1. 运行 `gh-proxy-client.exe`
2. 选择镜像、端口，点「启动代理」
3. 点「安装 CA」（需管理员）信任本地根证书
4. 点「设置系统代理」把系统代理指向本地
5. 浏览/clone GitHub 即走镜像

配置保存在同目录 `config.ini`；根证书 `gh-proxy-ca.pfx`。
```

Done. Final response.<|end|><|start|> assistant to=final<|message|>已完成：删除 Python 实现，改为 WinForms 原生客户端，MITM + 镜像重写全部在 C# 内完成。

验证：自动启动模式下代理端口 8787 工作，`raw.githubusercontent.com/.../README` 返回 200 + 正确内容。

文件：
- `gh-proxy-client.cs`（单文件 WinForms + 代理引擎）
- `build.ps1`
- `gh-proxy-client.exe`（已构建）

**未检查/风险**
- 仅处理单请求后关闭连接，无 keep-alive 复用，大流量性能一般。
- 证书安装到 LocalMachine 需管理员权限；非管理员时代理能启动但客户端 TLS 验证失败。
- 未做系统托盘/开机自启。