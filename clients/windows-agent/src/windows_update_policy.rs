//! Kintsugi owning Windows Update's own policy, when the patching policy says so (`manageWindowsUpdate`, Settings >
//! Patching Policy; `PatchingPolicySettings.ManageWindowsUpdate` on the server).
//!
//! **Why.** Left alone, Windows updates itself: it downloads, installs and restarts on its own schedule. An RMM that
//! patches the OS itself stops that with two values under the `AU` policy key, `NoAutoUpdate` = 1 and `AUOptions` = 1
//! (NinjaOne's "NinjaOne manages OS patches" sets exactly these). They do not stop Kintsugi, which installs through Windows
//! Update's own interface on its own cycle (`os_update`); they stop Windows doing it as well, and restarting a PC behind the
//! restart policy's back. While an RMM is installed the values are its; once it is gone nothing would set them, so this
//! sets the same two, and while both are present the two agree.
//!
//! **It puts back only what it wrote.** A value that already holds what Kintsugi wants (an RMM's) is left alone and not
//! recorded. A value Kintsugi changes is recorded with what was there before (`windows-update-policy.json`). Switched off,
//! on Windows Server, on removal (`self_removal`) and on uninstall (`--release-windows-update`, run by
//! `packaging/uninstall.ps1`), each recorded value that still holds Kintsugi's is put back (deleted if it was not there);
//! one somebody changed since is no longer Kintsugi's and is left alone. A PC must never be left with Windows' own updates
//! off and nothing managing them.
//!
//! **A leftover that stops the target release being offered (IP-1333).** While `manageWindowsUpdate` is on *and* the
//! patching policy names a `windowsTargetRelease`, Kintsugi also clears what stops Windows Update offering it, under the
//! parent key `HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate`: `DeferFeatureUpdates` = 1 or
//! `DeferFeatureUpdatesPeriodInDays` > 0 (both deleted), and a `TargetReleaseVersion` = 1 pin whose
//! `TargetReleaseVersionInfo` names a release older than the target (that value, the info and `ProductVersion` deleted).
//! A pin to the target or newer, or one that cannot be read as `YYH1`/`YYH2`, is left alone. Each deleted value is recorded
//! with what it held, the first time, exactly like the two above, and put back by the same paths unless somebody has set
//! it again since. **A Group Policy that sets these back would undo this every hour**, as it would the two above: switch
//! one of them off.
//!
//! **Never on Windows Server**, whose updates and restarts are its owner's (the unattended install's rule too). With no
//! cached policy yet nothing changes either way. Something else that sets these values differently (a Group Policy) and
//! this would undo each other every hour: switch one of them off.

use anyhow::Result;
use serde::{Deserialize, Serialize};

use crate::{config, logging, policy};

const AU_KEY: &str = r"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU";
/// The parent of [`AU_KEY`], where the feature-update deferral and the target-release pin live.
const WU_KEY: &str = r"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";

/// The values that hold a feature deferral, and the three that pin a release.
const DEFER_VALUES: [&str; 2] = ["DeferFeatureUpdates", "DeferFeatureUpdatesPeriodInDays"];
const PIN_VALUES: [&str; 3] = ["TargetReleaseVersion", "TargetReleaseVersionInfo", "ProductVersion"];

/// What Kintsugi sets: automatic updates off, and "never check" for the Windows versions that still read `AUOptions`.
const WANTED: [(&str, u32); 2] = [("NoAutoUpdate", 1), ("AUOptions", 1)];

#[derive(Debug, Default, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct State {
    #[serde(default)]
    written: Vec<Written>,
    /// Feature-update values Kintsugi deleted from [`WU_KEY`] and what each held. Absent in a file written before IP-1333.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    deleted: Vec<Deleted>,
}

/// A registry value, as the policy keys hold them: a number, or text.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(untagged)]
enum Value {
    Number(u32),
    Text(String),
}

/// A value Kintsugi deleted because it stopped the target release being offered, and what it held.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct Deleted {
    name: String,
    value: Value,
}

/// A value Kintsugi changed, and what was there before (`None`: it did not exist).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct Written {
    name: String,
    previous: Option<u32>,
}

impl State {
    fn load() -> Self {
        std::fs::read_to_string(config::windows_update_policy_path())
            .ok()
            .and_then(|text| serde_json::from_str(&text).ok())
            .unwrap_or_default()
    }

    fn save(&self) {
        let path = config::windows_update_policy_path();
        let saved = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(&path, text).map_err(Into::into));
        if let Err(err) = saved {
            logging::warn(&format!("could not save which Windows Update values Kintsugi set: {err:#}"));
        }
    }
}

/// DWORD values under one registry key, behind a trait so the rules are tested against a map.
trait Values {
    fn get(&self, name: &str) -> Option<u32>;
    fn set(&mut self, name: &str, value: u32) -> Result<()>;
    fn delete(&mut self, name: &str) -> Result<()>;
}

/// The values under [`WU_KEY`] that [`clear_feature_blocks`] reads and deletes and [`restore_feature_blocks`] puts back.
trait TypedValues {
    fn read(&self, name: &str) -> Option<Value>;
    fn write(&mut self, name: &str, value: &Value) -> Result<()>;
    fn remove(&mut self, name: &str) -> Result<()>;
}

/// A key under HKLM (or, in a test, HKCU), in the 64-bit view.
struct Registry {
    root: winreg::HKEY,
    path: &'static str,
}

impl Registry {
    fn au() -> Self {
        Self { root: winreg::enums::HKEY_LOCAL_MACHINE, path: AU_KEY }
    }

    fn windows_update() -> Self {
        Self { root: winreg::enums::HKEY_LOCAL_MACHINE, path: WU_KEY }
    }

    fn open(&self, write: bool) -> std::io::Result<winreg::RegKey> {
        use winreg::enums::{KEY_READ, KEY_WOW64_64KEY, KEY_WRITE};
        let root = winreg::RegKey::predef(self.root);
        if write {
            root.create_subkey_with_flags(self.path, KEY_READ | KEY_WRITE | KEY_WOW64_64KEY).map(|(key, _)| key)
        } else {
            root.open_subkey_with_flags(self.path, KEY_READ | KEY_WOW64_64KEY)
        }
    }
}

impl TypedValues for Registry {
    fn read(&self, name: &str) -> Option<Value> {
        let key = self.open(false).ok()?;
        key.get_value::<u32, _>(name).map(Value::Number).or_else(|_| key.get_value::<String, _>(name).map(Value::Text)).ok()
    }

    fn write(&mut self, name: &str, value: &Value) -> Result<()> {
        let key = self.open(true)?;
        match value {
            Value::Number(number) => key.set_value(name, number)?,
            Value::Text(text) => key.set_value(name, text)?,
        }
        Ok(())
    }

    fn remove(&mut self, name: &str) -> Result<()> {
        match self.open(true).and_then(|key| key.delete_value(name)) {
            Err(err) if err.kind() != std::io::ErrorKind::NotFound => Err(err.into()),
            _ => Ok(()),
        }
    }
}

impl Values for Registry {
    fn get(&self, name: &str) -> Option<u32> {
        self.open(false).ok()?.get_value::<u32, _>(name).ok()
    }

    fn set(&mut self, name: &str, value: u32) -> Result<()> {
        Ok(self.open(true)?.set_value(name, &value)?)
    }

    fn delete(&mut self, name: &str) -> Result<()> {
        match self.open(true).and_then(|key| key.delete_value(name)) {
            Err(err) if err.kind() != std::io::ErrorKind::NotFound => Err(err.into()),
            _ => Ok(()),
        }
    }
}

/// After each check-in: takes Windows Update's policy or gives it back, as the cached patching policy says.
pub fn tick() {
    let Some(policy) = policy::load_cached(&config::policy_cache_path()) else { return };
    let state = State::load();
    let manage = policy.manage_windows_update && !crate::system_info::is_server();
    if !manage && state.written.is_empty() && state.deleted.is_empty() {
        return;
    }

    let next = if manage { take(&mut Registry::au(), state.clone()) } else { give_back(&mut Registry::au(), state.clone()) };
    let target = policy.windows_target_release.as_deref().and_then(crate::feature_update::parse_release);
    let next = feature_step(&mut Registry::windows_update(), next, manage, target);
    if next != state {
        next.save();
    }
}

/// The feature-update half of a tick: clear the deferral and older pin while managing with a target to reach; otherwise
/// (management off, or the target cleared) put back what was deleted, because without a target a deferral or a pin is
/// somebody's choice and not something in the way.
fn feature_step(values: &mut dyn TypedValues, state: State, manage: bool, target: Option<crate::feature_update::Release>) -> State {
    match (manage, target) {
        (true, Some(target)) => clear_feature_blocks(values, state, target),
        _ => restore_feature_blocks(values, state),
    }
}

/// Puts back what Kintsugi set, whatever the policy says: on removal and on uninstall.
pub fn release() {
    let state = State::load();
    if !state.written.is_empty() || !state.deleted.is_empty() {
        let state = restore_feature_blocks(&mut Registry::windows_update(), give_back(&mut Registry::au(), state));
        state.save();
    }
}

fn wanted(name: &str) -> Option<u32> {
    WANTED.iter().find(|(wanted, _)| *wanted == name).map(|(_, value)| *value)
}

/// Sets each wanted value that does not already hold it, recording what was there the first time Kintsugi changes it.
fn take(values: &mut dyn Values, mut state: State) -> State {
    for (name, want) in WANTED {
        let current = values.get(name);
        if current == Some(want) {
            continue;
        }
        match values.set(name, want) {
            Ok(()) => {
                logging::info(&format!("Windows Update: set {name} to {want} (was {current:?}) so only Kintsugi installs and restarts"));
                if !state.written.iter().any(|written| written.name == name) {
                    state.written.push(Written { name: name.to_string(), previous: current });
                }
            }
            Err(err) => logging::warn(&format!("Windows Update: could not set {name}: {err:#}")),
        }
    }
    state
}

/// Puts back each recorded value that still holds what Kintsugi set. Keeps one whose restore failed, to try again.
fn give_back(values: &mut dyn Values, state: State) -> State {
    let mut kept = Vec::new();
    for written in state.written {
        // Somebody changed it since (or it is a name this build no longer sets): not Kintsugi's to touch any more.
        if wanted(&written.name).is_none() || values.get(&written.name) != wanted(&written.name) {
            continue;
        }
        let restored = match written.previous {
            Some(previous) => values.set(&written.name, previous),
            None => values.delete(&written.name),
        };
        match restored {
            Ok(()) => logging::info(&format!("Windows Update: put {} back to {:?}", written.name, written.previous)),
            Err(err) => {
                logging::warn(&format!("Windows Update: could not put {} back: {err:#}", written.name));
                kept.push(written);
            }
        }
    }
    State { written: kept, deleted: state.deleted }
}

/// The release a pin's `TargetReleaseVersionInfo` names, when it is older than `target`: the pin that keeps Windows Update
/// from offering the release Kintsugi is moving the PC to.
fn pin_is_behind(values: &dyn TypedValues, target: crate::feature_update::Release) -> bool {
    values.read("TargetReleaseVersion") == Some(Value::Number(1))
        && matches!(values.read("TargetReleaseVersionInfo"), Some(Value::Text(info)) if crate::feature_update::parse_release(&info).is_some_and(|pinned| pinned < target))
}

/// Deletes the feature deferral and an older release pin (see the module docs), recording each value with what it held the first
/// time. A value that cannot be deleted is not recorded.
fn clear_feature_blocks(values: &mut dyn TypedValues, mut state: State, target: crate::feature_update::Release) -> State {
    let deferred = values.read("DeferFeatureUpdates") == Some(Value::Number(1))
        || matches!(values.read("DeferFeatureUpdatesPeriodInDays"), Some(Value::Number(days)) if days > 0);
    let mut names: Vec<&str> = Vec::new();
    if deferred {
        names.extend(DEFER_VALUES);
    }
    if pin_is_behind(values, target) {
        names.extend(PIN_VALUES);
    }
    for name in names {
        let Some(held) = values.read(name) else { continue };
        match values.remove(name) {
            Ok(()) => {
                logging::info(&format!("Windows Update: removed {name} ({held:?}) because it stops Windows Update offering the target release"));
                if !state.deleted.iter().any(|deleted| deleted.name == name) {
                    state.deleted.push(Deleted { name: name.to_string(), value: held });
                }
            }
            Err(err) => logging::warn(&format!("Windows Update: could not remove {name}: {err:#}")),
        }
    }
    state
}

/// Puts back each value [`clear_feature_blocks`] deleted, unless somebody has set it again since (it is there now, whatever
/// it holds). Keeps one whose restore failed, to try again.
fn restore_feature_blocks(values: &mut dyn TypedValues, mut state: State) -> State {
    let mut kept = Vec::new();
    for deleted in std::mem::take(&mut state.deleted) {
        if (!DEFER_VALUES.contains(&deleted.name.as_str()) && !PIN_VALUES.contains(&deleted.name.as_str())) || values.read(&deleted.name).is_some() {
            continue;
        }
        match values.write(&deleted.name, &deleted.value) {
            Ok(()) => logging::info(&format!("Windows Update: put {} back to {:?}", deleted.name, deleted.value)),
            Err(err) => {
                logging::warn(&format!("Windows Update: could not put {} back: {err:#}", deleted.name));
                kept.push(deleted);
            }
        }
    }
    state.deleted = kept;
    state
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashMap;

    #[derive(Default)]
    struct Fake {
        values: HashMap<String, u32>,
        fail: bool,
    }

    impl Fake {
        fn with(pairs: &[(&str, u32)]) -> Self {
            Self { values: pairs.iter().map(|(name, value)| (name.to_string(), *value)).collect(), fail: false }
        }
    }

    impl Values for Fake {
        fn get(&self, name: &str) -> Option<u32> {
            self.values.get(name).copied()
        }
        fn set(&mut self, name: &str, value: u32) -> Result<()> {
            anyhow::ensure!(!self.fail, "access denied");
            self.values.insert(name.to_string(), value);
            Ok(())
        }
        fn delete(&mut self, name: &str) -> Result<()> {
            anyhow::ensure!(!self.fail, "access denied");
            self.values.remove(name);
            Ok(())
        }
    }

    fn written(name: &str, previous: Option<u32>) -> Written {
        Written { name: name.to_string(), previous }
    }

    #[test]
    fn an_rmms_values_are_left_alone_and_not_recorded() {
        let mut values = Fake::with(&[("NoAutoUpdate", 1), ("AUOptions", 1)]);

        let state = take(&mut values, State::default());

        assert_eq!(state, State::default());
        // Nothing recorded, so giving back later cannot remove what the RMM set.
        assert_eq!(give_back(&mut values, state), State::default());
        assert_eq!(values.get("NoAutoUpdate"), Some(1));
    }

    #[test]
    fn an_unmanaged_pc_gets_both_values_and_switching_off_removes_them() {
        let mut values = Fake::default();

        let state = take(&mut values, State::default());

        assert_eq!((values.get("NoAutoUpdate"), values.get("AUOptions")), (Some(1), Some(1)));
        assert_eq!(state.written, vec![written("NoAutoUpdate", None), written("AUOptions", None)]);

        let state = give_back(&mut values, state);
        assert_eq!(state, State::default());
        assert!(values.values.is_empty());
    }

    #[test]
    fn a_different_value_is_overwritten_and_put_back_as_it_was() {
        let mut values = Fake::with(&[("NoAutoUpdate", 0), ("AUOptions", 4)]);

        let state = take(&mut values, State::default());
        assert_eq!(state.written, vec![written("NoAutoUpdate", Some(0)), written("AUOptions", Some(4))]);

        give_back(&mut values, state);
        assert_eq!((values.get("NoAutoUpdate"), values.get("AUOptions")), (Some(0), Some(4)));
    }

    #[test]
    fn taking_again_keeps_what_was_there_the_first_time() {
        let mut values = Fake::default();
        let state = take(&mut values, State::default());
        // Something reverts one, and the next hour sets it again: what to put back is still "nothing".
        values.values.insert("AUOptions".to_string(), 4);

        let state = take(&mut values, state);

        assert_eq!(state.written, vec![written("NoAutoUpdate", None), written("AUOptions", None)]);
        assert_eq!(values.get("AUOptions"), Some(1));
    }

    #[test]
    fn a_value_somebody_changed_since_is_not_kintsugis_any_more() {
        let mut values = Fake::default();
        let state = take(&mut values, State::default());
        values.values.insert("AUOptions".to_string(), 3);

        let state = give_back(&mut values, state);

        assert_eq!(state, State::default());
        assert_eq!(values.get("NoAutoUpdate"), None);
        assert_eq!(values.get("AUOptions"), Some(3));
    }

    #[test]
    fn a_failed_write_records_nothing_and_a_failed_restore_is_kept_for_next_time() {
        let mut values = Fake { fail: true, ..Fake::default() };
        assert_eq!(take(&mut values, State::default()), State::default());

        let mut values = Fake::with(&[("NoAutoUpdate", 1)]);
        values.fail = true;
        let state = State { written: vec![written("NoAutoUpdate", None)], ..State::default() };

        assert_eq!(give_back(&mut values, state.clone()), state);
    }

    #[test]
    fn the_state_file_round_trips() {
        let state = State { written: vec![written("NoAutoUpdate", None), written("AUOptions", Some(4))], ..State::default() };
        let text = serde_json::to_string(&state).unwrap();

        assert_eq!(serde_json::from_str::<State>(&text).unwrap(), state);
        assert_eq!(serde_json::from_str::<State>("{}").unwrap(), State::default());
    }

    /// The same calls `Registry::au()` makes, against a scratch key under HKCU rather than the PC's real policy.
    #[test]
    fn the_registry_sets_reads_and_deletes_dwords() {
        let path: &'static str = Box::leak(format!(r"Software\Kintsugi-test-{}\AU", std::process::id()).into_boxed_str());
        let mut registry = Registry { root: winreg::enums::HKEY_CURRENT_USER, path };

        assert_eq!(registry.get("NoAutoUpdate"), None);
        let state = take(&mut registry, State::default());
        assert_eq!((registry.get("NoAutoUpdate"), registry.get("AUOptions")), (Some(1), Some(1)));

        assert_eq!(give_back(&mut registry, state), State::default());
        assert_eq!((registry.get("NoAutoUpdate"), registry.get("AUOptions")), (None, None));
        // Deleting what is not there is not an error.
        registry.delete("NoAutoUpdate").unwrap();

        let parent = path.trim_end_matches(r"\AU");
        let _ = winreg::RegKey::predef(winreg::enums::HKEY_CURRENT_USER).delete_subkey_all(parent);
    }

    /// The parent key's values, in a map, for the feature-deferral rules.
    #[derive(Default)]
    struct FakeWu {
        values: HashMap<String, Value>,
        fail: bool,
    }

    impl FakeWu {
        fn with(pairs: &[(&str, Value)]) -> Self {
            Self { values: pairs.iter().map(|(name, value)| (name.to_string(), value.clone())).collect(), fail: false }
        }
    }

    impl TypedValues for FakeWu {
        fn read(&self, name: &str) -> Option<Value> {
            self.values.get(name).cloned()
        }
        fn write(&mut self, name: &str, value: &Value) -> Result<()> {
            anyhow::ensure!(!self.fail, "access denied");
            self.values.insert(name.to_string(), value.clone());
            Ok(())
        }
        fn remove(&mut self, name: &str) -> Result<()> {
            anyhow::ensure!(!self.fail, "access denied");
            self.values.remove(name);
            Ok(())
        }
    }

    fn n(value: u32) -> Value {
        Value::Number(value)
    }

    fn t(value: &str) -> Value {
        Value::Text(value.to_string())
    }

    const TARGET: crate::feature_update::Release = (26, 2);

    fn pinned(info: &str) -> FakeWu {
        FakeWu::with(&[("TargetReleaseVersion", n(1)), ("TargetReleaseVersionInfo", t(info)), ("ProductVersion", t("Windows 11"))])
    }

    #[test]
    fn a_feature_deferral_is_deleted_and_put_back() {
        let mut values = FakeWu::with(&[("DeferFeatureUpdates", n(1)), ("DeferFeatureUpdatesPeriodInDays", n(90)), ("Other", n(7))]);

        let state = clear_feature_blocks(&mut values, State::default(), TARGET);

        assert_eq!(values.values.keys().collect::<Vec<_>>(), ["Other"]);
        assert_eq!(state.deleted, vec![Deleted { name: "DeferFeatureUpdates".into(), value: n(1) }, Deleted { name: "DeferFeatureUpdatesPeriodInDays".into(), value: n(90) }]);

        let state = restore_feature_blocks(&mut values, state);
        assert_eq!(state, State::default());
        assert_eq!((values.read("DeferFeatureUpdates"), values.read("DeferFeatureUpdatesPeriodInDays")), (Some(n(1)), Some(n(90))));
    }

    #[test]
    fn a_deferral_period_alone_is_enough_and_a_zero_period_is_not() {
        let mut values = FakeWu::with(&[("DeferFeatureUpdatesPeriodInDays", n(30))]);
        let state = clear_feature_blocks(&mut values, State::default(), TARGET);
        assert!(values.values.is_empty());
        assert_eq!(state.deleted.len(), 1);

        let mut values = FakeWu::with(&[("DeferFeatureUpdates", n(0)), ("DeferFeatureUpdatesPeriodInDays", n(0))]);
        assert_eq!(clear_feature_blocks(&mut values, State::default(), TARGET), State::default());
        assert_eq!(values.values.len(), 2);
    }

    #[test]
    fn an_older_pin_is_deleted_with_its_info_and_product_and_put_back() {
        let mut values = pinned("25H2");

        let state = clear_feature_blocks(&mut values, State::default(), TARGET);

        assert!(values.values.is_empty());
        assert_eq!(
            state.deleted,
            vec![
                Deleted { name: "TargetReleaseVersion".into(), value: n(1) },
                Deleted { name: "TargetReleaseVersionInfo".into(), value: t("25H2") },
                Deleted { name: "ProductVersion".into(), value: t("Windows 11") },
            ]
        );

        assert_eq!(restore_feature_blocks(&mut values, state), State::default());
        assert_eq!(values.read("TargetReleaseVersionInfo"), Some(t("25H2")));
        assert_eq!(values.read("TargetReleaseVersion"), Some(n(1)));
        assert_eq!(values.read("ProductVersion"), Some(t("Windows 11")));
    }

    #[test]
    fn a_pin_at_or_past_the_target_or_off_or_unreadable_is_left_alone() {
        for info in ["26H2", "27H1"] {
            let mut values = pinned(info);
            assert_eq!(clear_feature_blocks(&mut values, State::default(), TARGET), State::default(), "{info}");
            assert_eq!(values.values.len(), 3);
        }
        let mut off = pinned("25H2");
        off.values.insert("TargetReleaseVersion".into(), n(0));
        assert_eq!(clear_feature_blocks(&mut off, State::default(), TARGET), State::default());
        let mut unreadable = pinned("next year");
        assert_eq!(clear_feature_blocks(&mut unreadable, State::default(), TARGET), State::default());
        assert_eq!(unreadable.values.len(), 3);
    }

    #[test]
    fn clearing_the_target_while_managing_puts_the_deleted_values_back() {
        let mut values = pinned("25H2");
        let state = feature_step(&mut values, State::default(), true, Some(TARGET));
        assert!(values.values.is_empty());

        // Still managed, target cleared: the pin was somebody's choice after all.
        let state = feature_step(&mut values, state, true, None);
        assert_eq!(state, State::default());
        assert_eq!(values.read("TargetReleaseVersionInfo"), Some(t("25H2")));
        // And nothing is cleared again without a target.
        assert_eq!(feature_step(&mut values, State::default(), true, None), State::default());
        assert_eq!(values.values.len(), 3);

        // Management off puts back too.
        let mut values = pinned("25H2");
        let state = feature_step(&mut values, State::default(), true, Some(TARGET));
        assert_eq!(feature_step(&mut values, state, false, Some(TARGET)), State::default());
        assert_eq!(values.values.len(), 3);
    }

    #[test]
    fn a_value_somebody_set_again_is_not_put_back_over_theirs() {
        let mut values = FakeWu::with(&[("DeferFeatureUpdates", n(1)), ("DeferFeatureUpdatesPeriodInDays", n(90))]);
        let state = clear_feature_blocks(&mut values, State::default(), TARGET);
        values.values.insert("DeferFeatureUpdatesPeriodInDays".into(), n(7));

        let state = restore_feature_blocks(&mut values, state);

        assert_eq!(state, State::default());
        assert_eq!((values.read("DeferFeatureUpdates"), values.read("DeferFeatureUpdatesPeriodInDays")), (Some(n(1)), Some(n(7))));
    }

    #[test]
    fn what_was_deleted_the_first_time_is_what_is_kept_and_a_failed_delete_or_restore_is_not_lost() {
        let mut values = FakeWu::with(&[("DeferFeatureUpdates", n(1))]);
        let state = clear_feature_blocks(&mut values, State::default(), TARGET);
        // Something sets it again with another value, and the next hour clears it again.
        values.values.insert("DeferFeatureUpdates".into(), n(1));
        let again = clear_feature_blocks(&mut values, state.clone(), TARGET);
        assert_eq!(again, state);

        let mut stuck = FakeWu { fail: true, ..FakeWu::with(&[("DeferFeatureUpdates", n(1))]) };
        assert_eq!(clear_feature_blocks(&mut stuck, State::default(), TARGET), State::default());

        let mut stuck = FakeWu { fail: true, ..FakeWu::default() };
        assert_eq!(restore_feature_blocks(&mut stuck, state.clone()), state);
    }

    #[test]
    fn the_state_file_keeps_deleted_values_and_reads_a_file_from_before_them() {
        let state = State { written: vec![written("AUOptions", Some(4))], deleted: vec![Deleted { name: "ProductVersion".into(), value: t("Windows 11") }, Deleted { name: "DeferFeatureUpdates".into(), value: n(1) }] };
        assert_eq!(serde_json::from_str::<State>(&serde_json::to_string(&state).unwrap()).unwrap(), state);
        assert_eq!(serde_json::from_str::<State>(r#"{"written":[{"name":"AUOptions","previous":4}]}"#).unwrap().deleted, Vec::new());
    }

    /// The same calls `Registry::windows_update()` makes, against a scratch key under HKCU.
    #[test]
    fn the_registry_reads_and_restores_numbers_and_text() {
        let path: &'static str = Box::leak(format!(r"Software\Kintsugi-test-wu-{}", std::process::id()).into_boxed_str());
        let mut registry = Registry { root: winreg::enums::HKEY_CURRENT_USER, path };
        TypedValues::write(&mut registry, "TargetReleaseVersion", &n(1)).unwrap();
        TypedValues::write(&mut registry, "TargetReleaseVersionInfo", &t("25H2")).unwrap();

        let state = clear_feature_blocks(&mut registry, State::default(), TARGET);
        assert_eq!((TypedValues::read(&registry, "TargetReleaseVersion"), TypedValues::read(&registry, "TargetReleaseVersionInfo")), (None, None));

        assert_eq!(restore_feature_blocks(&mut registry, state), State::default());
        assert_eq!(TypedValues::read(&registry, "TargetReleaseVersion"), Some(n(1)));
        assert_eq!(TypedValues::read(&registry, "TargetReleaseVersionInfo"), Some(t("25H2")));

        let _ = winreg::RegKey::predef(winreg::enums::HKEY_CURRENT_USER).delete_subkey_all(path);
    }
}
