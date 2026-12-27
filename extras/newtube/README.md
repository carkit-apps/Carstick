# NewTube, changed for the car

[NewTube](https://github.com/aleixrodriala/newtube) by aleixrodriala is a touch app for YouTube, built on
[SmartTube](https://github.com/yuliskov/SmartTube) by yuliskov. The build on Carstick's release page is NewTube 1.17.2 with the
changes in [patches](patches/). Neither author, nor YouTube, made or approved it. Please do not report its problems to them.

**What is different:** a size made for a big car screen (175 %), no update check and no installing of other apps, nothing
fetched from servers outside Google, and SponsorBlock switched off until you turn it on.

**Building it:** each folder in `patches` belongs to one repository (`newtube`, and its submodules `SharedModules` and
`MediaServiceCore`). `BASE` names the commit; apply the patches there with `git am`, and build it as NewTube's README says.

**Licence:** [MIT](LICENSE), Copyright (c) 2020-present yuliskov, as the original.
