sing-box (https://github.com/SagerNet/sing-box)
==============================================

版本：1.14.4 windows/amd64
许可：GPL-3.0-or-later（见 LICENSE.txt）

为什么是独立进程
----------------
OrbytideUI 不在代码里链接、复制或改写 sing-box 的源码，只把 sing-box.exe
当作外部程序调用（`sing-box run -c config.json`），通过标准输入输出与本地
Clash API（127.0.0.1 随机端口 + 随机密钥）通信。两者是各自独立的程序，
因此本项目的授权不会因为分发这个二进制而改变；同样，修改 sing-box 本身
需要遵循 GPL-3.0。

运行时约定
----------
- 可执行文件：<程序目录>\singbox\sing-box.exe
- 生成配置：%LocalAppData%\OrbytideUI\singbox\config.json
- 内核日志：%LocalAppData%\OrbytideUI\singbox\sing-box.log
- 混合入站：默认 127.0.0.1:7890（可在设置 → 代理中修改）
- 控制接口：Clash API，仅监听 127.0.0.1 的随机端口，密钥每次启动随机生成

生命周期
--------
- 随应用启动（可在设置中关闭），应用退出时强制结束整个进程树
- 看门狗每 2 秒检查一次进程存活，异常退出会自动重启并在界面提示；
  一分钟内连续崩溃 5 次后停止自动重启，等待用户处理

替换内核
--------
直接把新版本的 sing-box.exe 覆盖到本目录即可；界面会在设置 → 代理里
显示当前内核版本。
