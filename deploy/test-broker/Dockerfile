FROM eclipse-mosquitto:2@sha256:fa12172a051310efe5bcb7a6a11b77bd5faacb82cbacd7742aa758bf024fd8e4
COPY mosquitto.conf /mosquitto/config/mosquitto.conf
COPY start.sh /usr/local/bin/reeve-mosquitto-start
RUN chmod 0755 /usr/local/bin/reeve-mosquitto-start && chown root:root /usr/local/bin/reeve-mosquitto-start
USER mosquitto
CMD ["/usr/local/bin/reeve-mosquitto-start"]
