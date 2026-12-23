package libgm

import "maps"

// SavedCookies returns a copy of the cookies MarshalJSON writes: the accepted ones, without what a rejected response set.
// It reads nothing else of the session, so it can be called while a request refreshes the token.
func (ad *AuthData) SavedCookies() map[string]string {
	ad.CookiesLock.RLock()
	defer ad.CookiesLock.RUnlock()
	if ad.lastAcceptedCookies != nil {
		return maps.Clone(ad.lastAcceptedCookies)
	}
	return maps.Clone(ad.Cookies)
}
