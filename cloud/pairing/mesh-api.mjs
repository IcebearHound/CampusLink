// Room signaling transports only data-channel SDP, never file contents.
const seats = 8;
const inviteMs = 10 * 60_000, sessionMs = 4 * 60 * 60_000;

export function prioritizeDirectSdp(sdp) {
  const lines = sdp.split(/\r?\n/);
  if (lines.filter(l => l.startsWith("m=")).length !== 1 ||
      lines.filter(l => l.startsWith("a=candidate:")).length > 64) return null;
  let count = 0;
  const result = lines.flatMap(line => {
    if (!line.startsWith("a=candidate:")) return line;
    const fields = line.split(/ +/);
    const priority = Number(fields[3]), address = fields[4] ?? "";
    if (fields[1] !== "1" || !/^(udp|tcp)$/i.test(fields[2] ?? "") ||
        !Number.isInteger(priority) || priority < 1 || priority > 0x7effffff ||
        !/^\d{1,5}$/.test(fields[5] ?? "") || fields[6] !== "typ" ||
        !["host","srflx","prflx"].includes(fields[7])) return [];
    // Keep mDNS addresses: browsers may hide the actual IP. Never signal a
    // relay. Raise the IPv6 candidate priority relative to IPv4 on both sides.
    const ipv6 = address.includes(":") && !/^::ffff:/i.test(address);
    const type = (priority >>> 24) % 32;
    const preference = (ipv6 ? 94 : /\.local\.?$/i.test(address) ? 62 : 30) + type;
    fields[3] = String(preference * 0x1000000 + (priority & 0xffffff));
    count++;
    return fields.join(" ");
  }).join("\r\n");
  return count ? result : null;
}

export async function handleMesh(lobby, action, data, now, util) {
  const {response,fail,hex,shortCode,codeOk,keyOk,nameOk,sdpOk} = util;
  const absent = () => fail(404, "房间或成员已失效。");
  const bad = () => fail(400, "房间请求无效。");
  const makeMember = name => ({id:hex(12),key:hex(16),name,state:"pending"});
  const invitation = r => ({inviteCode:r.inviteCode ?? r.code,inviteUntil:r.inviteUntil});
  const ticket = (r,m) => response({code:r.code,id:m.id,key:m.key,owner:m.id===r.owner,inviteUntil:r.inviteUntil});
  const members = r => Object.values(r.members);
  const pairKey = (a,b) => [a,b].sort().join(":");
  if (action === "meshcreate") {
    if (!nameOk(data.name)) return bad();
    lobby.cleanup(now);
    if (lobby.sql.exec("SELECT COUNT(*) AS n FROM rooms").one().n >= 1000) return fail(503,"配对服务繁忙。");
    const code = lobby.allocateCode(shortCode);
    const owner = makeMember(data.name);
    owner.state = "active";
    const r = {id:hex(12),code,mesh:true,owner:owner.id,inviteUntil:now+inviteMs,
      expires:now+sessionMs,members:{[owner.id]:owner},links:{}};
    lobby.sql.exec("INSERT INTO rooms VALUES(?,?,?,?)",r.id,r.code,r.expires,JSON.stringify(r));
    await lobby.ensureCleanup(r.expires);
    return ticket(r,owner);
  }
  const read = () => codeOk(data.code) ? lobby.get(data.code,"code") : null;
  const room = action === "meshjoin" && codeOk(data.code) ? lobby.getByInvite(data.code,now) ?? read() : read();
  if (!room?.mesh) return absent();
  if (action === "meshjoin") {
    if (!nameOk(data.name)) return bad();
    if (!room.owner || now >= room.inviteUntil || data.code !== (room.inviteCode ?? room.code))
      return fail(410,"邀请已过期或已更新，请向房主索取新邀请。");
    if (Array.isArray(data.joined) && data.joined.includes(room.code)) return fail(409,"此设备已在该设备组。");
    if (members(room).length >= seats) return fail(409,"房间最多容纳 8 台设备（含待允许的设备）。");
    const m = makeMember(data.name);
    room.members[m.id] = m;
    lobby.save(room);
    return ticket(room,m);
  }
  if (!keyOk(data.key) || !/^[a-f0-9]{24}$/.test(data.id) || room.members[data.id]?.key !== data.key) return absent();
  const me = data.id, amOwner = room.owner === me;
  if (action === "meshinvite") {
    if (!amOwner) return fail(403,"请由房主邀请新设备。");
    room.inviteCode = lobby.allocateCode(shortCode);
    room.inviteUntil = Math.min(now+inviteMs,room.expires);
    lobby.save(room);
    return response({...invitation(room),revision:room.revision});
  }
  const remove = id => {
    delete room.members[id];
    for (const key of Object.keys(room.links)) if (key.split(":").includes(id)) delete room.links[key];
  };
  if (action === "meshstatus") {
    if (data.after === (room.revision ?? 0)) await lobby.waitForSlot(room,"mesh-"+me);
    const fresh = read();
    const mine = fresh?.id === room.id && fresh.members[me];
    if (!mine) return absent();
    const publicMember = ({id,name}) => ({id,name});
    const visible = mine.state === "active" ? members(fresh).filter(m=>m.id!==me && m.state==="active") : [];
    return response({revision:fresh.revision ?? 0,state:mine.state,inviting:!!fresh.owner && Date.now()<fresh.inviteUntil,
      ...(amOwner ? invitation(fresh) : {}),
      ...(mine.state === "active" && fresh.firstJoinedName ? {firstJoinedName:fresh.firstJoinedName} : {}),
      pending:amOwner ? members(fresh).filter(m=>m.state==="pending").map(publicMember) : [],
      peers:visible.map(m => {
        const link = fresh.links[pairKey(me,m.id)];
        return {...publicMember(m),...(me<m.id ? {answer:link?.answer} : {offer:link?.offer})};
      })
    });
  }
  if (action === "meshleave") {
    remove(me);
    if (amOwner) {
      room.owner = null;
      for (const m of members(room)) if (m.state === "pending") remove(m.id);
    }
    if (members(room).length) lobby.save(room);
    else lobby.remove(room);
    return response({ok:true});
  }
  if (typeof data.peer !== "string" || !/^[a-f0-9]{24}$/.test(data.peer) || data.peer === me) return bad();
  const other = room.members[data.peer];
  if (action === "meshdecide") {
    if (!amOwner || other?.state !== "pending" || typeof data.allow !== "boolean") return fail(409,"此加入请求已结束。");
    if (data.allow) {
      room.firstJoinedName ??= members(room).find(m=>m.id!==me && m.state==="active")?.name ?? other.name;
      other.state = "active";
    }
    else remove(other.id);
  } else if (action === "meshsignal") {
    if (room.members[me].state !== "active" || other?.state !== "active") return fail(403,"两台设备都必须先获准加入。");
    const type = me < other.id ? "offer" : "answer";
    if (!sdpOk(data.sdp) || data.type !== type) return bad();
    const sdp = prioritizeDirectSdp(data.sdp);
    if (!sdp) return bad();
    const key = pairKey(me,other.id);
    const link = room.links[key] ??= {};
    if (type === "answer" && !link.offer) return fail(409,"未收到直连邀请。");
    if (link[type]) {
      if (sdp === link[type]) return response({ok:true});
      return fail(409,"此设备对已交换过连接描述。");
    }
    link[type] = sdp;
  } else return bad();
  lobby.save(room);
  return response({ok:true});
}
