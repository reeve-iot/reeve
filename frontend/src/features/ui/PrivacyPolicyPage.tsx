import Box from '@mui/material/Box'
import Container from '@mui/material/Container'
import Divider from '@mui/material/Divider'
import Paper from '@mui/material/Paper'
import Typography from '@mui/material/Typography'

export function PrivacyPolicyPage() {
  return (
    <Box sx={{ bgcolor: 'background.default', minHeight: '100vh', py: 6 }}>
      <Container maxWidth="md">
        <Paper elevation={2} sx={{ p: { xs: 3, md: 6 } }}>
          <Typography variant="h4" sx={{ fontWeight: 700 }} gutterBottom>
            Privacy policy
          </Typography>
          <Typography variant="body2" color="textSecondary" gutterBottom>
            Last updated: {new Date().toLocaleDateString('en-US', { year: 'numeric', month: 'long', day: 'numeric' })}
          </Typography>

          <Divider sx={{ my: 3 }} />

          <Section title="1. Introduction">
            Welcome to Reeve. We are committed to protecting your personal information and your right to privacy.
            This Privacy Policy explains how we collect, use, disclose, and safeguard your information when you use our
            application. Please read this policy carefully. If you disagree with its terms, please discontinue use of
            the application.
          </Section>

          <Section title="2. Information we collect">
            We may collect information that you provide directly to us, including:
            <ul>
              <li>Account credentials (username, email address, password hash)</li>
              <li>Profile information (name, preferences)</li>
              <li>Device data (smart home device states, automation configurations, schedules)</li>
              <li>Usage data (feature interactions, log entries for troubleshooting)</li>
            </ul>
            We do not sell, trade, or otherwise transfer your personally identifiable information to outside parties.
          </Section>

          <Section title="3. How we use your information">
            We use the information we collect to:
            <ul>
              <li>Provide, operate, and maintain the application</li>
              <li>Authenticate and manage your account</li>
              <li>Execute automations and control smart home devices on your behalf</li>
              <li>Send you technical notices or support messages</li>
              <li>Detect and prevent fraud or abuse</li>
              <li>Comply with legal obligations</li>
            </ul>
          </Section>

          <Section title="4. Data storage and security">
            Your data is stored on servers you control (self-hosted) or on servers operated by us, depending on your
            deployment configuration. We implement appropriate technical and organizational measures to protect your
            personal data against accidental or unlawful destruction, loss, alteration, or unauthorized disclosure.
            However, no method of transmission over the Internet or electronic storage is 100% secure, and we cannot
            guarantee absolute security.
          </Section>

          <Section title="5. Third-party integrations">
            The application may integrate with third-party services (e.g., Zigbee2MQTT). When you enable
            such integrations, data may be shared with those third parties in accordance with their own privacy
            policies. We encourage you to review the privacy policies of any third-party services you connect.
          </Section>

          <Section title="6. Cookies and local storage">
            We use browser local storage and session storage to maintain your authentication state and user
            preferences. We do not use third-party tracking cookies.
          </Section>

          <Section title="7. Data retention">
            We retain your personal data only for as long as necessary to fulfil the purposes outlined in this Privacy
            Policy, unless a longer retention period is required or permitted by law. You may request deletion of your
            account and associated data at any time by contacting an administrator.
          </Section>

          <Section title="8. Your rights">
            Depending on your location, you may have the following rights regarding your personal data:
            <ul>
              <li>Right of access — request a copy of your personal data</li>
              <li>Right to rectification — request correction of inaccurate data</li>
              <li>Right to erasure — request deletion of your personal data</li>
              <li>Right to restriction of processing</li>
              <li>Right to data portability</li>
              <li>Right to object to processing</li>
            </ul>
            To exercise any of these rights, please contact your system administrator.
          </Section>

          <Section title="9. Children's privacy">
            The application is not directed to children under the age of 16. We do not knowingly collect personal
            information from children under 16. If you become aware that a child has provided us with personal data,
            please contact the administrator so that appropriate action can be taken.
          </Section>

          <Section title="10. Changes to this policy">
            We may update this Privacy Policy from time to time. We will notify you of any changes by updating the
            "Last updated" date at the top of this page. Your continued use of the application after any changes
            constitutes your acceptance of the new Privacy Policy.
          </Section>

          <Section title="11. Contact us">
            If you have questions or concerns about this Privacy Policy, please contact the system administrator or
            the person responsible for your Reeve deployment.
          </Section>
        </Paper>
      </Container>
    </Box>
  )
}

function Section({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <Box sx={{ mb: 3 }}>
      <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
        {title}
      </Typography>
      <Typography variant="body2" color="textSecondary" component="div" sx={{ lineHeight: 1.8 }}>
        {children}
      </Typography>
    </Box>
  )
}
