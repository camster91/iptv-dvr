export type Links = {playlist: string; guide: string};

/** Most IPTV providers run the same kind of server, where both links follow from the address and the login. */
export function linksFromLogin(server: string, username: string, password: string): Links | null {
  let address: URL;
  try { address = new URL(/^https?:\/\//i.test(server.trim()) ? server.trim() : 'http://' + server.trim()); } catch { return null; }
  if (!address.hostname || !username.trim() || !password.trim()) return null;
  const login = new URLSearchParams({username: username.trim(), password: password.trim()});
  const link = (file: string, extra = '') => `${address.origin}/${file}?${login}${extra}`;
  return {playlist: link('get.php', '&type=m3u_plus&output=ts'), guide: link('xmltv.php')};
}

/** The guide link that belongs to a playlist link with a login in it, or nothing when it can’t be told. */
export function guideFor(playlist: string): string {
  try {
    const url = new URL(playlist), username = url.searchParams.get('username'), password = url.searchParams.get('password');
    return url.pathname.endsWith('/get.php') && username && password
      ? `${url.origin}${url.pathname.slice(0, -'get.php'.length)}xmltv.php?${new URLSearchParams({username, password})}` : '';
  } catch { return ''; }
}
