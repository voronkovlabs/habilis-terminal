#!/usr/bin/env bash
# Sets up real FTP and SSH servers on a throwaway Linux machine (a GitHub runner) for Habilis.Ftp.Tests, LiveServerTests.
# Run it as root. Never on a computer someone uses: it makes a user "habi" and starts servers.
#   ftp-test-servers.sh <folder for the keys> <user who runs the tests>
set -Eeuo pipefail
trap 'echo "failed at line $LINENO: $BASH_COMMAND" >&2' ERR
target=$1
keys=$(mktemp -d) # a folder of Windows, under WSL, would leave private keys open to everyone
runner=$2

apt-get update -q
DEBIAN_FRONTEND=noninteractive apt-get install -yq openssh-server proftpd-core proftpd-mod-crypto openssl libwrap0 iproute2 >/dev/null
systemctl stop proftpd 2>/dev/null || true
{ command -v aa-teardown || echo "no aa-teardown"; }; aa-teardown 2>/dev/null || true # AppArmor lets ProFTPD read only its usual files; this machine is thrown away
# The packages of the two FTP servers exclude each other: vsftpd is unpacked beside it.
packages=$(mktemp -d)
(cd "$packages" && chmod 755 . && apt-get download -q vsftpd && dpkg -x vsftpd_*.deb .)
cp "$packages/etc/pam.d/vsftpd" /etc/pam.d/vsftpd
touch /etc/ftpusers
id ftp >/dev/null 2>&1 || useradd -r -d /srv -s /usr/sbin/nologin ftp

useradd -m -s /bin/bash habi
echo 'habi:right' | chpasswd
install -d -o habi -g habi -m 777 /srv/habi

# A server that kept this script's output open would keep WSL waiting for it.
start() { "$@" </dev/null >"/var/log/habi-${1##*/}.log" 2>&1 || { cat "/var/log/habi-${1##*/}.log"; return 1; }; }

mkdir -p "$keys"
ssh-keygen -q -t ed25519 -N '' -f "$keys/plain"
ssh-keygen -q -t rsa -b 3072 -N 'secret' -f "$keys/locked"
ssh-keygen -q -t ecdsa -m PEM -N '' -f "$keys/pem"
ssh-keygen -q -t rsa -b 3072 -N '' -f "$keys/agent"
ssh-keygen -q -t ed25519 -N '' -f "$keys/signed"
ssh-keygen -q -t ed25519 -N '' -f "$keys/stranger"
ssh-keygen -q -t ed25519 -N '' -f "$keys/ca"
ssh-keygen -q -s "$keys/ca" -I test -n habi "$keys/signed.pub"
install -d -o habi -g habi -m 700 /home/habi/.ssh
cat "$keys"/{plain,locked,pem,agent}.pub > /home/habi/.ssh/authorized_keys
chown habi:habi /home/habi/.ssh/authorized_keys

mkdir -p /run/sshd
sshd_on() { # port, then lines of configuration
  { echo "Port $1"
    echo "PidFile /run/sshd-$1.pid"
    echo "HostKey /etc/ssh/ssh_host_ed25519_key"
    echo "HostKey /etc/ssh/ssh_host_rsa_key"
    echo "TrustedUserCAKeys /etc/ssh/habi-ca.pub"
    echo "Subsystem sftp internal-sftp"
    # The tests fail to sign in on purpose. Older servers do not know the setting.
    if /usr/sbin/sshd -T -o PerSourcePenalties=no >/dev/null 2>&1; then echo "PerSourcePenalties no"; fi
    printf '%s\n' "${@:2}"; } > "/etc/ssh/sshd-$1"
  start /usr/sbin/sshd -f "/etc/ssh/sshd-$1" -E "/var/log/sshd-$1.log"
}
cp "$keys/ca.pub" /etc/ssh/habi-ca.pub
ssh-keygen -A >/dev/null
sshd_on 2201 'PasswordAuthentication yes' 'KbdInteractiveAuthentication no' 'UsePAM yes'
sshd_on 2202 'PasswordAuthentication no' 'KbdInteractiveAuthentication yes' 'UsePAM yes'
sshd_on 2203 'KbdInteractiveAuthentication yes' 'UsePAM yes' 'AuthenticationMethods publickey,keyboard-interactive'

openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj /CN=habi-test -keyout /etc/ssl/habi.key -out /etc/ssl/certs/habi.pem 2>/dev/null

chmod 644 /etc/ssl/habi.key # a throwaway key; ProFTPD reads it as its own user
mkdir -p /var/run/vsftpd/empty
vsftpd_on() {
  { echo "listen=YES"; echo "listen_port=$1"; echo "background=YES"; echo "local_root=/srv"
    echo "write_enable=YES"; echo "chmod_enable=YES"; echo "local_umask=022"; echo "secure_chroot_dir=/var/run/vsftpd/empty"
    echo "pam_service_name=vsftpd"; echo "pasv_min_port=$2"; echo "pasv_max_port=$(($2 + 200))"
    printf '%s\n' "${@:3}"; } > "/etc/vsftpd-$1.conf"
  start "$packages/usr/sbin/vsftpd" "/etc/vsftpd-$1.conf"
}
# TLS or nothing, and the data connection must resume the session of the control connection: the strictest usual setting.
vsftpd_on 2211 31000 anonymous_enable=NO local_enable=YES ssl_enable=YES force_local_logins_ssl=YES force_local_data_ssl=YES \
  require_ssl_reuse=YES ssl_ciphers=HIGH rsa_cert_file=/etc/ssl/certs/habi.pem rsa_private_key_file=/etc/ssl/habi.key
vsftpd_on 2212 32000 anonymous_enable=YES local_enable=NO anon_root=/srv no_anon_password=YES

proftpd_on() {
  { echo "Include /etc/proftpd/modules.conf"; echo "ServerName habi"; echo "ServerType standalone"; echo "Port $1"; echo "UseIPv6 off"
    echo "PidFile /run/proftpd-$1.pid"; echo "ScoreboardFile /run/proftpd-$1.scoreboard"; echo "User proftpd"; echo "Group nogroup"
    echo "PassivePorts $2 $(($2 + 200))"; echo "AllowOverwrite on"; echo "RequireValidShell off"; echo "MaxInstances 30"
    printf '%s\n' "${@:3}"; } > "/etc/proftpd/habi-$1.conf"
  start proftpd -c "/etc/proftpd/habi-$1.conf"
}
grep -q mod_tls /etc/proftpd/modules.conf || echo 'LoadModule mod_tls.c' >> /etc/proftpd/modules.conf
sed -i 's/^#\s*LoadModule mod_tls.c/LoadModule mod_tls.c/' /etc/proftpd/modules.conf
proftpd_on 2221 33000 'MaxClientsPerUser 2'
proftpd_on 2222 34000 'TLSEngine on' 'TLSOptions UseImplicitSSL' 'TLSRequired on' 'TLSRSACertificateFile /etc/ssl/certs/habi.pem' 'TLSRSACertificateKeyFile /etc/ssl/habi.key'

mkdir -p "$target"
cp "$keys"/* "$target"/
chown -R "$runner" "$target"
chmod 600 "$target"/* 2>/dev/null || true
sleep 1
ss -ltnp | grep -E ':22[0-9]{2} '
