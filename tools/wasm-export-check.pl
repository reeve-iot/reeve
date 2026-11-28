#!/usr/bin/perl
use strict;
use warnings;

my %required_by_kind = (
    block            => [qw(describe execute)],
    notificationsink => [qw(describe send test)],
    httpendpoint     => [qw(describe handle_request)],
    trigger          => [qw(describe on_event)],
    mqttsubscriber   => [qw(describe on_event)],
    devicedriver     => [qw(describe on_event execute)],
);

@ARGV == 2 or die "usage: $0 <example-dir> <module.wasm>\n";
my ($example_dir, $module_path) = @ARGV;

sub slurp {
    my ($path) = @_;
    open my $fh, '<:raw', $path or die "$path: $!\n";
    local $/;
    return scalar <$fh>;
}

my $source = join '', map { slurp($_) } (glob("$example_dir/*.go"), glob("$example_dir/src/*.rs"), glob("$example_dir/*.py"));

sub kind_key { lc($_[0] =~ s/_//gr) }

my %kinds;
for my $declared ($source =~ /reeve\.NewDescriptor\(\s*reeve\.Kind(\w+)/g) {
    exists $required_by_kind{ kind_key($declared) }
        or die "$example_dir: unknown plugin kind Kind$declared; add it to \%required_by_kind in $0\n";
    $kinds{ kind_key($declared) } = 1;
}
for my $declared ($source =~ /PluginDescriptor(?:::|\.)(\w+)\(/g) {
    $kinds{ kind_key($declared) } = 1 if exists $required_by_kind{ kind_key($declared) };
}
keys %kinds == 1
    or die "$example_dir: expected one plugin kind in the descriptor, found " . (join(', ', sort keys %kinds) || 'none') . "\n";
my ($kind) = keys %kinds;

my @required = @{ $required_by_kind{$kind} };
push @required, 'handle_peer_call'
    if $source =~ /ExposePeerCall\(\)|expose_peer_call\(\)|(?:ExposesPeerCall|exposes_peer_call)\s*[:=]\s*[Tt]rue\b/;

my $module = slurp($module_path);
my $offset = 8;
substr($module, 0, 4) eq "\0asm" or die "$module_path: not a WebAssembly module\n";

sub leb128 {
    my ($value, $shift) = (0, 0);
    while (1) {
        $offset < length $module or die "$module_path: truncated module\n";
        my $byte = ord substr($module, $offset++, 1);
        $value |= ($byte & 0x7f) << $shift;
        return $value unless $byte & 0x80;
        $shift += 7;
    }
}

my %exported;
while ($offset < length $module) {
    my $section_id = ord substr($module, $offset++, 1);
    my $section_size = leb128();
    my $section_end = $offset + $section_size;
    if ($section_id == 7) {
        for (1 .. leb128()) {
            my $name_length = leb128();
            my $name = substr($module, $offset, $name_length);
            $offset += $name_length;
            my $export_kind = ord substr($module, $offset++, 1);
            leb128();
            $exported{$name} = 1 if $export_kind == 0;
        }
    }
    $offset = $section_end;
}

my @missing = grep { !$exported{$_} } @required;
die "$module_path ($kind): missing export(s) " . join(', ', @missing) . "; exports " . join(', ', sort keys %exported) . "\n" if @missing;
print "$module_path ($kind): exports " . join(', ', @required) . "\n";
