; Simplified Chinese overlay for Inno Setup 6 (paired with compiler:Default.isl)

[LangOptions]
LanguageName=简体中文
LanguageID=$0804
LanguageCodePage=936
DialogFontName=Microsoft YaHei UI
DialogFontSize=9
WelcomeFontName=Microsoft YaHei UI
WelcomeFontSize=12

[Messages]
SetupAppTitle=安装程序
SetupWindowTitle=安装 - %1
UninstallAppTitle=卸载
UninstallAppFullTitle=%1 卸载程序

InformationTitle=提示
ConfirmTitle=确认
ErrorTitle=错误

SetupLdrStartupMessage=即将安装 %1，是否继续？
SetupAlreadyRunning=安装程序已在运行中。
AdminPrivilegesRequired=安装此程序需要管理员权限。
OnlyOnTheseArchitectures=此程序仅支持在以下处理器架构的 Windows 系统上安装：%n%n%1
WinVersionTooLowError=此程序需要 %1 版本 %2 或更高版本。

ButtonBack=< 上一步(&B)
ButtonNext=下一步(&N) >
ButtonInstall=立即安装(&I)
ButtonOK=确定
ButtonCancel=取消
ButtonYes=是(&Y)
ButtonYesToAll=全部是(&A)
ButtonNo=否(&N)
ButtonNoToAll=全部否(&O)
ButtonFinish=完成(&F)
ButtonBrowse=浏览(&R)...
ButtonWizardBrowse=浏览(&R)...
ButtonNewFolder=新建文件夹(&M)

ExitSetupTitle=退出安装程序
ExitSetupMessage=安装尚未完成。如果现在退出，程序将不会被安装。%n%n您可以稍后再次运行安装程序以完成安装。%n%n确定要退出安装吗？

WelcomeLabel1=欢迎使用 [name] 安装向导
WelcomeLabel2=本程序将在您的电脑上安装 [name/ver]。%n%n建议您在继续安装前保存正在进行的工作。
ClickNext=点击“下一步”继续，或点击“取消”退出安装。

WizardLicense=许可协议
LicenseLabel=在继续安装前，请阅读以下重要信息。
LicenseLabel3=请仔细阅读以下开源许可协议。您必须接受本协议条款才能继续安装。
LicenseAccepted=我同意此协议(&A)
LicenseNotAccepted=我不同意此协议(&D)

WizardSelectDir=选择目标位置
SelectDirDesc=您希望将 [name] 安装到哪里？
SelectDirLabel3=安装程序将把 [name] 安装到以下文件夹中。
SelectDirBrowseLabel=点击“下一步”继续。如需选择其他文件夹，请点击“浏览”。
DiskSpaceGBLabel=至少需要 [gb] GB 可用磁盘空间。
DiskSpaceMBLabel=至少需要 [mb] MB 可用磁盘空间。

WizardSelectTasks=选择附加任务
SelectTasksDesc=您希望在安装过程中执行哪些附加任务？
SelectTasksLabel2=请选择在安装 [name] 时希望执行的附加任务，然后点击“下一步”。

WizardReady=准备安装
ReadyLabel1=安装程序已准备好在您的电脑上安装 [name]。
ReadyLabel2a=点击“立即安装”开始安装，或点击“上一步”检查和修改设置。
ReadyMemoDir=目标安装位置：
ReadyMemoTasks=附加任务：

WizardPreparing=正在准备安装
PreparingDesc=安装程序正在准备将 [name] 安装到您的电脑中。

WizardInstalling=正在安装
InstallingLabel=正在安装 [name]，请稍候...

FinishedHeadingLabel=[name] 安装完成
FinishedLabelNoIcons=安装程序已在您的电脑上完成 [name] 的安装。
FinishedLabel=安装程序已在您的电脑上完成 [name] 的安装。您可以通过桌面或开始菜单快捷方式启动控制台。
ClickFinish=点击“完成”退出安装向导。
RunEntryShellExec=运行 %1

StatusExtractFiles=正在释放程序文件...
StatusCreateIcons=正在创建快捷方式...
StatusCreateIniEntries=正在写入配置...
StatusCreateRegistryEntries=正在写入系统注册信息...
StatusRegisterFiles=正在注册组件...
StatusSavingUninstall=正在保存卸载信息...
StatusRunProgram=正在完成安装配置...
StatusRollback=正在回滚更改...

ConfirmUninstall=确定要彻底卸载 %1 及其所有组件吗？
UninstalledAll=%1 已成功从您的电脑中移除。
UninstalledMost=%1 卸载完成，部分目录可能需要手动清理。
UninstallStatusLabel=请稍候，正在从您的电脑中移除 %1...

[CustomMessages]
AdditionalIcons=快捷方式：
CreateDesktopIcon=创建桌面快捷方式(&D)
TakeoverGroup=硬件控制与守护服务：
EnableTakeoverTask=启用无损接管（安装独立硬件服务、屏蔽原厂冲突并开启托盘自启）
LaunchAfterInstall=安装完成后立即启动机械革命控制台
StatusConfiguringService=正在配置独立硬件服务与无损接管...
