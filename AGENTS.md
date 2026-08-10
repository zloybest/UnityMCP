# UnityMCP contributor notes

- UnityMCP is a Unity 6 Editor-only UPM package.
- Preserve `.meta` files and their GUIDs when moving or renaming Unity assets.
- Keep the package independent from host-project assemblies. Optional integrations must
  use runtime discovery or reflection.
- Update `README.md`, `Documentation~/UnityMCP.md`, and `CHANGELOG.md` when public setup
  steps or protocol behavior changes.
- Run the package Edit Mode tests from a Unity host project that lists
  `com.zloybest.unitymcp` in its `testables` array.
- Use Conventional Commits.
