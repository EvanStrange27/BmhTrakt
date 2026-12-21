# BmhTrakt 项目约定

每次版本更新都在本机打包，不使用 GitHub 网页或 GitHub Actions 打包。确认本机检出的提交与发布标签 `vX.Y.Z` 一致后，运行 `./scripts/Build-Release.ps1 -Version X.Y.Z`，将本机生成的安装包、完整更新包、更新清单和校验文件上传到 GitHub Releases，逐项核对远端 SHA-256 后发布为最新稳定版。

确认新版已成为最新稳定版且更新包、更新清单和校验文件齐全后，在本机使用已安装的 BmhTrakt 托盘菜单「检查更新」，完成下载和重启，并核对实际运行版本。
