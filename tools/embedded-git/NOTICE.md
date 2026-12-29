# ResourceManager Windows Git tools

ResourceManager starts the following unmodified programs as separate processes. The bundled archives are fetched and checked at build time. Running a project requires no separate download.

- [MinGit for Windows 2.56.1.windows.2 x64](https://github.com/git-for-windows/git/releases/tag/v2.56.1.windows.2) is distributed with its original LICENSE.txt, package versions and bundled component license directories. See [Git sources](https://github.com/git-for-windows/git/tree/v2.56.1.windows.2), [the Windows build scripts](https://github.com/git-for-windows/build-extra) and [the upstream release archive](https://github.com/git-for-windows/git/releases/download/v2.56.1.windows.2/Git-2.56.1.2-64-bit.tar.bz2).
- [Git LFS 3.8.1 for Windows amd64](https://github.com/git-lfs/git-lfs/releases/tag/v3.8.1) is distributed with GitLfs.LICENSE.md. [Source tree](https://github.com/git-lfs/git-lfs/tree/v3.8.1) and [dependency versions](https://github.com/git-lfs/git-lfs/blob/v3.8.1/go.mod).

The distribution keeps Git in the MinGit directory and Git LFS in GitLfs. Project history and LFS data are stored separately. The programs use their own licenses. No global Git installation or system PATH change is required.
