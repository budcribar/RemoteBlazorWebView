//! A map whose string keys ignore ASCII case, like the C# relay's `StringComparer.OrdinalIgnoreCase`
//! dictionaries for machine and request ids.

use std::collections::HashMap;

pub struct CiMap<V>(HashMap<String, V>);

impl<V> Default for CiMap<V> {
    fn default() -> Self {
        Self(HashMap::new())
    }
}

impl<V> CiMap<V> {
    pub fn get(&self, key: &str) -> Option<&V> {
        self.0.get(&key.to_ascii_lowercase())
    }

    pub fn get_mut(&mut self, key: &str) -> Option<&mut V> {
        self.0.get_mut(&key.to_ascii_lowercase())
    }

    pub fn insert(&mut self, key: &str, value: V) -> Option<V> {
        self.0.insert(key.to_ascii_lowercase(), value)
    }

    pub fn remove(&mut self, key: &str) -> Option<V> {
        self.0.remove(&key.to_ascii_lowercase())
    }

    pub fn contains_key(&self, key: &str) -> bool {
        self.0.contains_key(&key.to_ascii_lowercase())
    }

    /// Keys come back in lower case; the values keep the id as it was sent.
    pub fn iter(&self) -> impl Iterator<Item = (&String, &V)> {
        self.0.iter()
    }

    pub fn values(&self) -> impl Iterator<Item = &V> {
        self.0.values()
    }

    pub fn values_mut(&mut self) -> impl Iterator<Item = &mut V> {
        self.0.values_mut()
    }

    pub fn retain(&mut self, mut keep: impl FnMut(&mut V) -> bool) {
        self.0.retain(|_, value| keep(value));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn keys_ignore_case() {
        let mut map = CiMap::default();
        assert_eq!(map.insert("Machine-A", 1), None);
        assert_eq!(map.insert("MACHINE-a", 2), Some(1));
        assert_eq!(map.values().count(), 1);
        assert_eq!(map.get("machine-A"), Some(&2));
        assert!(map.contains_key("MACHINE-A"));
        assert_eq!(map.remove("mAcHiNe-a"), Some(2));
        assert_eq!(map.get("Machine-A"), None);
    }
}
